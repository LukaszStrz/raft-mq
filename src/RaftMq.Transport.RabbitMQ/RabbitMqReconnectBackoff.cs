namespace RaftMq.Transport.RabbitMQ;

/// <summary>
/// Exponential backoff with jitter for reconnect attempts.
/// </summary>
internal static class RabbitMqReconnectBackoff
{
    /// <summary>
    /// The wait before a reconnect attempt: <paramref name="initial"/> doubled per earlier failed
    /// attempt, capped at <paramref name="max"/>, then scaled to between half and all of that value.
    /// </summary>
    /// <param name="attempt">How many attempts failed since the connection was lost (0 for the first).</param>
    /// <param name="initial">The base wait for the first attempt.</param>
    /// <param name="max">The longest wait.</param>
    /// <param name="jitter">A value in [0, 1) that picks the point between half and all of the wait.</param>
    /// <returns>The wait.</returns>
    public static TimeSpan Delay(int attempt, TimeSpan initial, TimeSpan max, double jitter)
    {
        // 2^30 times any initial delay of at least 1 ms already exceeds the largest allowed maximum.
        var exponent = Math.Clamp(attempt, 0, 30);
        var ticks = Math.Min((double)initial.Ticks * (1L << exponent), max.Ticks);
        return TimeSpan.FromTicks((long)(ticks / 2 * (1 + Math.Clamp(jitter, 0, 1))));
    }
}
