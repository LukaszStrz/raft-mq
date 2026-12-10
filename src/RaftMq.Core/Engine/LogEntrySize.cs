namespace RaftMq.Engine;

/// <summary>
/// Estimates how many bytes a log entry takes on the wire, for the <c>MaxBatchBytes</c> limit.
/// </summary>
/// <remarks>
/// The estimate is an upper bound for the default JSON serializer: the payload as base64 (which the
/// JSON writer emits unescaped), plus a fixed allowance for the entry's index, term, kind,
/// timestamp, property names and punctuation at their longest. Tests check the bound against the
/// real serializer, including a payload that encodes to all <c>+</c>.
/// </remarks>
internal static class LogEntrySize
{
    /// <summary>
    /// The allowance for everything but the payload, at its longest: two 19-digit numbers, the
    /// longest kind name, a timestamp with seven fractional digits and an offset (whose sign may
    /// be escaped), property names, quotes, colons, commas and braces.
    /// </summary>
    public const int Overhead = 192;

    /// <summary>
    /// Gets the upper bound of <paramref name="entry"/>'s encoded size in bytes.
    /// </summary>
    public static long Estimate(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Overhead + PayloadBound(entry.Payload.Length);
    }

    /// <summary>
    /// Gets a payload's encoded size: base64, four characters per three bytes.
    /// </summary>
    public static long PayloadBound(int payloadLength) => 4 * ((payloadLength + 2L) / 3);
}
