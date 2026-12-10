using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace RaftMq.Engine;

/// <summary>
/// The payload of a <see cref="LogEntryKind.Configuration"/> entry: a format byte, then the voters,
/// the learners and the tombstones, each as a 32-bit big-endian count followed by that many 16-byte
/// node ids.
/// </summary>
internal static class ConfigurationPayload
{
    private const byte Format = 1;
    private const int IdSize = 16;

    /// <summary>
    /// Writes a configuration as an entry payload.
    /// </summary>
    public static byte[] Encode(ClusterConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var count = configuration.Voters.Count + configuration.Learners.Count + configuration.Tombstones.Count;
        var payload = new byte[1 + (3 * sizeof(int)) + (count * IdSize)];
        payload[0] = Format;
        var offset = 1;
        foreach (var set in (ReadOnlySpan<IReadOnlyCollection<NodeId>>)[configuration.Voters, configuration.Learners, configuration.Tombstones])
        {
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset), set.Count);
            offset += sizeof(int);
            foreach (var id in set)
            {
                id.WriteBigEndian(payload.AsSpan(offset));
                offset += IdSize;
            }
        }

        return payload;
    }

    /// <summary>
    /// Reads an entry payload.
    /// </summary>
    /// <returns>Whether the payload is a well-formed, valid configuration.</returns>
    public static bool TryDecode(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out ClusterConfiguration? configuration)
    {
        configuration = null;
        if (payload.IsEmpty || payload[0] != Format)
        {
            return false;
        }

        payload = payload[1..];
        if (!TryReadIds(ref payload, out var voters)
            || !TryReadIds(ref payload, out var learners)
            || !TryReadIds(ref payload, out var tombstones)
            || !payload.IsEmpty)
        {
            return false;
        }

        try
        {
            configuration = new ClusterConfiguration(voters, learners, tombstones);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads an entry payload that must be valid, such as one from the node's own log.
    /// </summary>
    /// <exception cref="InvalidDataException">The payload is not a valid configuration.</exception>
    public static ClusterConfiguration Decode(ReadOnlySpan<byte> payload) =>
        TryDecode(payload, out var configuration)
            ? configuration
            : throw new InvalidDataException("A configuration entry does not hold a valid configuration.");

    private static bool TryReadIds(ref ReadOnlySpan<byte> payload, out NodeId[] ids)
    {
        ids = [];
        if (payload.Length < sizeof(int))
        {
            return false;
        }

        var count = BinaryPrimitives.ReadInt32BigEndian(payload);
        payload = payload[sizeof(int)..];
        if (count < 0 || count > payload.Length / IdSize)
        {
            return false;
        }

        ids = new NodeId[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = NodeId.FromBigEndian(payload);
            payload = payload[IdSize..];
        }

        return true;
    }
}
