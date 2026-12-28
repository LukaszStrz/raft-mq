using System.Buffers.Binary;
using System.Runtime.InteropServices;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <summary>
/// The engine's snapshot layout: a header with the replicated client sessions and split-bootstrap
/// state, then the bytes the application's <see cref="IStateMachine.CreateSnapshotAsync"/> wrote.
/// </summary>
/// <remarks>
/// The header is the 4 ASCII bytes <c>RMQS</c>, a format version byte, the length of the session
/// block as a little-endian 64-bit integer, the session block (<see cref="ClientSessions.WriteTo"/>),
/// the length of the split-bootstrap block as a little-endian 32-bit integer, and that block
/// (<see cref="SplitBootstrapState.WriteTo"/>).
/// </remarks>
internal static class SnapshotFormat
{
    private const byte Version = 2;
    private const int MaxSplitBlockBytes = 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "RMQS"u8;

    /// <summary>
    /// Writes the header with <paramref name="sessions"/> and <paramref name="split"/> (none
    /// recorded if <see langword="null"/>). The application's snapshot follows it.
    /// </summary>
    public static void WriteHeader(Stream destination, ClientSessions sessions, SplitBootstrapState? split = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(sessions);
        using var block = new MemoryStream();
        sessions.WriteTo(block);
        Span<byte> header = stackalloc byte[13];
        Magic.CopyTo(header);
        header[4] = Version;
        BinaryPrimitives.WriteInt64LittleEndian(header[5..], block.Length);
        destination.Write(header);
        block.Position = 0;
        block.CopyTo(destination);

        using var splitBlock = new MemoryStream();
        (split ?? SplitBootstrapState.Empty).WriteTo(splitBlock);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, (int)splitBlock.Length);
        destination.Write(length);
        splitBlock.Position = 0;
        splitBlock.CopyTo(destination);
    }

    /// <summary>
    /// Opens a read-only stream over snapshot bytes held in memory, without copying them when possible.
    /// </summary>
    public static MemoryStream OpenRead(ReadOnlyMemory<byte> data) =>
        MemoryMarshal.TryGetArray(data, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(data.ToArray(), writable: false);

    /// <summary>
    /// Reads the header and leaves <paramref name="source"/> at the start of the application's snapshot.
    /// </summary>
    /// <returns>The client sessions the snapshot holds.</returns>
    /// <exception cref="InvalidDataException">The data is not an engine snapshot.</exception>
    public static ClientSessions ReadHeader(Stream source, TimeSpan sessionTimeout) =>
        ReadHeader(source, sessionTimeout, out _);

    /// <summary>
    /// Reads the header and leaves <paramref name="source"/> at the start of the application's snapshot.
    /// </summary>
    /// <param name="source">The snapshot.</param>
    /// <param name="sessionTimeout">The client session timeout.</param>
    /// <param name="split">The split-bootstrap state the snapshot holds.</param>
    /// <returns>The client sessions the snapshot holds.</returns>
    /// <exception cref="InvalidDataException">The data is not an engine snapshot.</exception>
    public static ClientSessions ReadHeader(Stream source, TimeSpan sessionTimeout, out SplitBootstrapState split)
    {
        ArgumentNullException.ThrowIfNull(source);
        Span<byte> header = stackalloc byte[13];
        if (source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length
            || !header[..4].SequenceEqual(Magic)
            || header[4] != Version)
        {
            throw new InvalidDataException("The snapshot does not start with a known raft-mq header.");
        }

        var length = BinaryPrimitives.ReadInt64LittleEndian(header[5..]);
        if (length < 0 || length > Array.MaxLength)
        {
            throw new InvalidDataException("The snapshot's session block is damaged.");
        }

        var block = new byte[length];
        if (source.ReadAtLeast(block, block.Length, throwOnEndOfStream: false) != block.Length)
        {
            throw new InvalidDataException("The snapshot ends inside its session block.");
        }

        Span<byte> splitLength = stackalloc byte[sizeof(int)];
        if (source.ReadAtLeast(splitLength, splitLength.Length, throwOnEndOfStream: false) != splitLength.Length)
        {
            throw new InvalidDataException("The snapshot ends before its split-bootstrap block.");
        }

        var splitSize = BinaryPrimitives.ReadInt32LittleEndian(splitLength);
        if (splitSize < 0 || splitSize > MaxSplitBlockBytes)
        {
            throw new InvalidDataException("The snapshot's split-bootstrap block is damaged.");
        }

        var splitBlock = new byte[splitSize];
        if (source.ReadAtLeast(splitBlock, splitBlock.Length, throwOnEndOfStream: false) != splitBlock.Length)
        {
            throw new InvalidDataException("The snapshot ends inside its split-bootstrap block.");
        }

        split = SplitBootstrapState.ReadFrom(splitBlock);
        using var blockStream = new MemoryStream(block, writable: false);
        return ClientSessions.ReadFrom(blockStream, sessionTimeout);
    }
}

/// <summary>
/// One piece of the stored snapshot, read for an <c>InstallSnapshot</c>.
/// </summary>
/// <param name="Data">The bytes from the requested offset, at most the requested count.</param>
/// <param name="Done">Whether the piece ends the snapshot.</param>
internal readonly record struct SnapshotChunk(ReadOnlyMemory<byte> Data, bool Done);

/// <summary>
/// The node's access to the snapshot in <see cref="IRaftStorage"/>, shared by the applier (which
/// takes snapshots), the storage writer (which stores snapshots received from the leader) and the
/// node loop (which reads chunks to send). It knows what the stored snapshot covers, and keeps a
/// chunk from being read while a newer snapshot replaces it.
/// </summary>
internal sealed class SnapshotStore : IDisposable
{
    private readonly IRaftStorage _storage;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SnapshotMetadata? _current;
    private long _currentBytes;

    /// <summary>
    /// Creates the store over <paramref name="storage"/>, whose snapshot is <paramref name="current"/>
    /// and holds <paramref name="currentBytes"/> bytes (0 if unknown).
    /// </summary>
    public SnapshotStore(IRaftStorage storage, SnapshotMetadata? current, long currentBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _storage = storage;
        _current = current;
        _currentBytes = currentBytes;
    }

    /// <summary>
    /// Gets what the stored snapshot covers, or <see langword="null"/> without one.
    /// </summary>
    public SnapshotMetadata? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Gets the size of the stored snapshot, or 0 without one or if its size is unknown.
    /// </summary>
    public long CurrentBytes => Volatile.Read(ref _currentBytes);

    /// <summary>
    /// Stores a snapshot unless the stored one already reaches as far.
    /// </summary>
    /// <returns>Whether the snapshot was stored.</returns>
    public async ValueTask<bool> SaveAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(data);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_current is { } current && current.LastIncludedIndex >= metadata.LastIncludedIndex)
            {
                return false;
            }

            var bytes = data.CanSeek ? data.Length - data.Position : 0;
            await _storage.SaveSnapshotAsync(metadata, data, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _currentBytes, bytes);
            Volatile.Write(ref _current, metadata);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> bytes of the stored snapshot from
    /// <paramref name="offset"/>, if the stored snapshot is still the one in
    /// <paramref name="metadata"/> and no snapshot is being stored right now.
    /// </summary>
    /// <returns>The chunk, or <see langword="null"/> to try again later.</returns>
    public async ValueTask<SnapshotChunk?> TryReadChunkAsync(SnapshotMetadata metadata, long offset, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        if (!_lock.Wait(0, CancellationToken.None))
        {
            return null;
        }

        try
        {
            if (_current is not { } current
                || current.LastIncludedIndex != metadata.LastIncludedIndex
                || current.LastIncludedTerm != metadata.LastIncludedTerm)
            {
                return null;
            }

            var stream = await _storage.OpenSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            await using (stream.ConfigureAwait(false))
            {
                await SkipAsync(stream, offset, cancellationToken).ConfigureAwait(false);
                var buffer = new byte[maxBytes];
                var read = await stream.ReadAtLeastAsync(buffer, maxBytes, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                var done = read < maxBytes || (stream.CanSeek
                    ? stream.Position >= stream.Length
                    : await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) == 0);
                return new SnapshotChunk(buffer.AsMemory(0, read), done);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _lock.Dispose();

    private static async ValueTask SkipAsync(Stream stream, long offset, CancellationToken ct)
    {
        if (stream.CanSeek)
        {
            stream.Position = Math.Min(offset, stream.Length);
            return;
        }

        var scratch = new byte[81920];
        while (offset > 0)
        {
            var read = await stream.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, offset)), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            offset -= read;
        }
    }
}
