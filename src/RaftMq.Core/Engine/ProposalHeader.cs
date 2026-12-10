using System.Buffers.Binary;

namespace RaftMq.Engine;

/// <summary>
/// The session header the engine puts in front of the application's command in the payload of a
/// <see cref="LogEntryKind.Command"/> entry: the proposal's id and the client's floor
/// (<c>ackedUpTo</c>), which replicated client sessions use to apply the command once.
/// </summary>
/// <remarks>
/// Layout, little-endian: the client id (16 bytes, <see cref="Guid.TryWriteBytes(Span{byte})"/>
/// order), the sequence (8 bytes) and <c>ackedUpTo</c> (8 bytes), then the command. The state
/// machine never sees the header: the applier hands it an entry whose payload is the command alone.
/// </remarks>
internal readonly record struct ProposalHeader(ProposalId Id, long AckedUpTo)
{
    /// <summary>
    /// The size of the header in bytes.
    /// </summary>
    public const int Size = 32;

    /// <summary>
    /// Returns the payload of a command entry: this header followed by <paramref name="command"/>.
    /// </summary>
    public byte[] Prepend(ReadOnlySpan<byte> command)
    {
        var payload = new byte[Size + command.Length];
        Id.ClientId.TryWriteBytes(payload);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(16), Id.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(24), AckedUpTo);
        command.CopyTo(payload.AsSpan(Size));
        return payload;
    }

    /// <summary>
    /// Splits a command entry's payload into its header and the command.
    /// </summary>
    /// <returns><see langword="false"/> if the payload holds no valid header.</returns>
    public static bool TryRead(ReadOnlyMemory<byte> payload, out ProposalHeader header, out ReadOnlyMemory<byte> command)
    {
        header = default;
        command = default;
        if (payload.Length < Size)
        {
            return false;
        }

        var span = payload.Span;
        var clientId = new Guid(span[..16]);
        var sequence = BinaryPrimitives.ReadInt64LittleEndian(span[16..]);
        if (clientId == Guid.Empty || sequence < 1)
        {
            return false;
        }

        header = new ProposalHeader(new ProposalId(clientId, sequence), BinaryPrimitives.ReadInt64LittleEndian(span[24..]));
        command = payload[Size..];
        return true;
    }
}
