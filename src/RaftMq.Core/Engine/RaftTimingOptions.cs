namespace RaftMq.Engine;

/// <summary>
/// The engine's timers. Defaults follow the spec's Timing table.
/// </summary>
internal sealed record RaftTimingOptions
{
    /// <summary>
    /// Gets the default timing.
    /// </summary>
    public static RaftTimingOptions Default { get; } = new();

    /// <summary>
    /// Gets the shortest election timeout. Each timeout is drawn uniformly from
    /// [<see cref="ElectionTimeoutMin"/>, <see cref="ElectionTimeoutMax"/>].
    /// </summary>
    public TimeSpan ElectionTimeoutMin { get; init; } = TimeSpan.FromMilliseconds(1000);

    /// <summary>
    /// Gets the longest election timeout.
    /// </summary>
    public TimeSpan ElectionTimeoutMax { get; init; } = TimeSpan.FromMilliseconds(2000);

    /// <summary>
    /// Gets how often a leader sends heartbeats.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Gets how often a node sends its discovery heartbeat on the control channel.
    /// </summary>
    public TimeSpan DiscoveryHeartbeatInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets how long a client session may stay idle, in cluster time (the leaders' entry stamps),
    /// before every node expires it.
    /// </summary>
    public TimeSpan ClientSessionTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Throws if the timing cannot work: a non-positive value, an empty-or-inverted election range,
    /// a heartbeat interval not shorter than the shortest election timeout, or a non-positive
    /// client session timeout.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ElectionTimeoutMin, TimeSpan.Zero, nameof(ElectionTimeoutMin));
        ArgumentOutOfRangeException.ThrowIfLessThan(ElectionTimeoutMax, ElectionTimeoutMin, nameof(ElectionTimeoutMax));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HeartbeatInterval, TimeSpan.Zero, nameof(HeartbeatInterval));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(HeartbeatInterval, ElectionTimeoutMin, nameof(HeartbeatInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(DiscoveryHeartbeatInterval, TimeSpan.Zero, nameof(DiscoveryHeartbeatInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ClientSessionTimeout, TimeSpan.Zero, nameof(ClientSessionTimeout));
    }
}
