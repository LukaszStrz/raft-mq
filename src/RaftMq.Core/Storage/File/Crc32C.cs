using System.Buffers.Binary;
using System.Numerics;

namespace RaftMq.Storage;

/// <summary>
/// CRC-32C (Castagnoli), which <see cref="FileStorage"/> uses to detect torn or damaged records.
/// </summary>
internal static class Crc32C
{
    /// <summary>
    /// Computes the checksum of <paramref name="data"/>.
    /// </summary>
    /// <param name="data">The bytes.</param>
    /// <returns>The checksum.</returns>
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        while (data.Length >= sizeof(ulong))
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
            data = data[sizeof(ulong)..];
        }

        foreach (var b in data)
        {
            crc = BitOperations.Crc32C(crc, b);
        }

        return ~crc;
    }
}
