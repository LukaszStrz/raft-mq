using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;

namespace RaftMq;

/// <summary>
/// A ready-made state machine: a map from string keys to byte values, for demos, tests and simple
/// use.
/// </summary>
/// <remarks>
/// <para>
/// Propose commands made by <see cref="SetCommand"/> and <see cref="DeleteCommand"/>. Read the
/// applied state locally with <see cref="TryGetValue"/> or <see cref="Items"/>, from any thread;
/// a local read may be stale. Keys compare by ordinal.
/// </para>
/// <para>
/// A set returns the key's previous value, and a delete the removed value; both return an empty
/// result when the key had no value. A malformed command throws <see cref="FormatException"/> and
/// changes nothing.
/// </para>
/// </remarks>
public sealed class KeyValueStateMachine : IStateMachine
{
    private const byte SetOperation = 1;
    private const byte DeleteOperation = 2;
    private const byte SnapshotVersion = 1;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private ImmutableSortedDictionary<string, ReadOnlyMemory<byte>> _items =
        ImmutableSortedDictionary.Create<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the applied key-value pairs, sorted by key. The result does not change as later
    /// commands apply.
    /// </summary>
    public ImmutableSortedDictionary<string, ReadOnlyMemory<byte>> Items => Volatile.Read(ref _items);

    /// <summary>
    /// Gets the number of keys.
    /// </summary>
    public int Count => Items.Count;

    /// <summary>
    /// Creates a command that sets <paramref name="key"/> to <paramref name="value"/>.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    /// <returns>The command, to pass to <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public static byte[] SetCommand(string key, ReadOnlySpan<byte> value)
    {
        ArgumentNullException.ThrowIfNull(key);
        var keyLength = StrictUtf8.GetByteCount(key);
        var command = new byte[1 + 4 + keyLength + value.Length];
        command[0] = SetOperation;
        BinaryPrimitives.WriteInt32LittleEndian(command.AsSpan(1), keyLength);
        StrictUtf8.GetBytes(key, command.AsSpan(5));
        value.CopyTo(command.AsSpan(5 + keyLength));
        return command;
    }

    /// <summary>
    /// Creates a command that removes <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>The command, to pass to <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public static byte[] DeleteCommand(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var keyLength = StrictUtf8.GetByteCount(key);
        var command = new byte[1 + 4 + keyLength];
        command[0] = DeleteOperation;
        BinaryPrimitives.WriteInt32LittleEndian(command.AsSpan(1), keyLength);
        StrictUtf8.GetBytes(key, command.AsSpan(5));
        return command;
    }

    /// <summary>
    /// Gets the applied value of <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value, if the key has one.</param>
    /// <returns>Whether the key has a value.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public bool TryGetValue(string key, out ReadOnlyMemory<byte> value)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Items.TryGetValue(key, out value);
    }

    /// <inheritdoc/>
    public ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var command = entry.Payload.Span;
        if (command.Length < 5 || command[0] is not (SetOperation or DeleteOperation))
        {
            throw new FormatException("The command is not a key-value command.");
        }

        var keyLength = BinaryPrimitives.ReadInt32LittleEndian(command[1..]);
        if (keyLength < 0 || keyLength > command.Length - 5)
        {
            throw new FormatException("The command's key length is out of range.");
        }

        var key = Decode(command.Slice(5, keyLength));
        var rest = command[(5 + keyLength)..];
        var items = _items;
        items.TryGetValue(key, out var previous);
        if (command[0] == SetOperation)
        {
            Volatile.Write(ref _items, items.SetItem(key, rest.ToArray()));
        }
        else if (rest.Length != 0)
        {
            throw new FormatException("A delete command has bytes after its key.");
        }
        else
        {
            Volatile.Write(ref _items, items.Remove(key));
        }

        return ValueTask.FromResult(previous);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The snapshot is a version byte, the number of keys, then each key and value with its length,
    /// in key order. Lengths are 32-bit little-endian.
    /// </remarks>
    public async ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var items = Items;
        var buffer = new MemoryStream();
        buffer.WriteByte(SnapshotVersion);
        WriteInt32(buffer, items.Count);
        foreach (var (key, value) in items)
        {
            var keyBytes = StrictUtf8.GetBytes(key);
            WriteInt32(buffer, keyBytes.Length);
            buffer.Write(keyBytes);
            WriteInt32(buffer, value.Length);
            buffer.Write(value.Span);
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="FormatException"><paramref name="source"/> does not hold a snapshot of this state machine.</exception>
    public async ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _items, ReadSnapshot(buffer.GetBuffer().AsMemory(0, (int)buffer.Length)));
    }

    private static ImmutableSortedDictionary<string, ReadOnlyMemory<byte>> ReadSnapshot(ReadOnlyMemory<byte> snapshot)
    {
        var position = 0;
        if (snapshot.Length < 1 || snapshot.Span[0] != SnapshotVersion)
        {
            throw new FormatException("The snapshot is not a key-value snapshot of a known version.");
        }

        position++;
        var count = ReadInt32(snapshot.Span, ref position);
        var builder = ImmutableSortedDictionary.CreateBuilder<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var key = Decode(ReadBlock(snapshot.Span, ref position));
            var value = ReadBlock(snapshot.Span, ref position).ToArray();
            if (!builder.TryAdd(key, value))
            {
                throw new FormatException("The snapshot holds a key twice.");
            }
        }

        if (position != snapshot.Length)
        {
            throw new FormatException("The snapshot has bytes after its last key.");
        }

        return builder.ToImmutable();
    }

    private static ReadOnlySpan<byte> ReadBlock(ReadOnlySpan<byte> data, ref int position)
    {
        var length = ReadInt32(data, ref position);
        if (length < 0 || length > data.Length - position)
        {
            throw new FormatException("The snapshot is truncated.");
        }

        var block = data.Slice(position, length);
        position += length;
        return block;
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, ref int position)
    {
        if (data.Length - position < 4)
        {
            throw new FormatException("The snapshot is truncated.");
        }

        var value = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
        position += 4;
        if (value < 0)
        {
            throw new FormatException("The snapshot holds a negative length.");
        }

        return value;
    }

    private static void WriteInt32(MemoryStream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static string Decode(ReadOnlySpan<byte> key)
    {
        try
        {
            return StrictUtf8.GetString(key);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FormatException("The key is not valid UTF-8.", ex);
        }
    }
}
