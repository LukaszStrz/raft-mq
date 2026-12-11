using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace RaftMq.Engine;

/// <summary>
/// The replicated state split-bootstrap detection decides on, as of an applied index: whether an
/// application command was applied up to it, and the other incarnations a rejected
/// <see cref="LogEntryKind.Dissolve"/> recorded. Every member computes the same state from the same
/// committed entries, and snapshots carry it (<see cref="SnapshotFormat"/>).
/// </summary>
/// <param name="CommandApplied">Whether a <see cref="LogEntryKind.Command"/> entry was applied.</param>
/// <param name="Recorded">The incarnations of the other clusters a rejected <c>Dissolve</c> recorded.</param>
internal sealed record SplitBootstrapState(bool CommandApplied, ImmutableSortedSet<string> Recorded)
{
    // An incarnation is 32 hex characters; leave room, but stop a damaged block from allocating much.
    private const int MaxIncarnationBytes = 256;

    /// <summary>
    /// Gets the state of a cluster that applied nothing yet.
    /// </summary>
    public static SplitBootstrapState Empty { get; } = new(false, ImmutableSortedSet.Create<string>(StringComparer.Ordinal));

    /// <summary>
    /// Writes the state as a block: a flag byte, the count of recorded incarnations as a
    /// little-endian 32-bit integer, and each as a length-prefixed UTF-8 string.
    /// </summary>
    public void WriteTo(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Span<byte> number = stackalloc byte[sizeof(int)];
        destination.WriteByte(CommandApplied ? (byte)1 : (byte)0);
        BinaryPrimitives.WriteInt32LittleEndian(number, Recorded.Count);
        destination.Write(number);
        foreach (var incarnation in Recorded)
        {
            var bytes = Encoding.UTF8.GetBytes(incarnation);
            BinaryPrimitives.WriteInt32LittleEndian(number, bytes.Length);
            destination.Write(number);
            destination.Write(bytes);
        }
    }

    /// <summary>
    /// Reads a block <see cref="WriteTo"/> wrote.
    /// </summary>
    /// <exception cref="InvalidDataException">The block is damaged.</exception>
    public static SplitBootstrapState ReadFrom(ReadOnlySpan<byte> block)
    {
        if (block.Length < 1 + sizeof(int) || block[0] > 1)
        {
            throw new InvalidDataException("The snapshot's split-bootstrap block is damaged.");
        }

        var commandApplied = block[0] == 1;
        var count = BinaryPrimitives.ReadInt32LittleEndian(block[1..]);
        block = block[(1 + sizeof(int))..];
        if (count < 0 || count > block.Length / sizeof(int))
        {
            throw new InvalidDataException("The snapshot's split-bootstrap block is damaged.");
        }

        var recorded = ImmutableSortedSet.CreateBuilder<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var length = block.Length >= sizeof(int) ? BinaryPrimitives.ReadInt32LittleEndian(block) : -1;
            if (length < 0 || length > MaxIncarnationBytes || length > block.Length - sizeof(int))
            {
                throw new InvalidDataException("The snapshot's split-bootstrap block is damaged.");
            }

            recorded.Add(Encoding.UTF8.GetString(block.Slice(sizeof(int), length)));
            block = block[(sizeof(int) + length)..];
        }

        if (!block.IsEmpty)
        {
            throw new InvalidDataException("The snapshot's split-bootstrap block is damaged.");
        }

        return new SplitBootstrapState(commandApplied, recorded.ToImmutable());
    }
}

/// <summary>
/// The payload of a <see cref="LogEntryKind.Dissolve"/> entry: a format byte, then the incarnation
/// of the other cluster, in UTF-8.
/// </summary>
internal static class DissolvePayload
{
    private const byte Format = 1;
    private const int MaxIncarnationBytes = 256;

    public static byte[] Encode(string otherIncarnation)
    {
        ArgumentException.ThrowIfNullOrEmpty(otherIncarnation);
        var length = Encoding.UTF8.GetByteCount(otherIncarnation);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, MaxIncarnationBytes, nameof(otherIncarnation));
        var payload = new byte[1 + length];
        payload[0] = Format;
        Encoding.UTF8.GetBytes(otherIncarnation, payload.AsSpan(1));
        return payload;
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out string? otherIncarnation)
    {
        otherIncarnation = null;
        if (payload.Length < 2 || payload.Length > 1 + MaxIncarnationBytes || payload[0] != Format)
        {
            return false;
        }

        otherIncarnation = Encoding.UTF8.GetString(payload[1..]);
        return true;
    }
}
