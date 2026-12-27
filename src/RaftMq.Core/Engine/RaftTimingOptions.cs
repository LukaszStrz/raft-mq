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
    /// Gets how long a node that locked a bootstrap set may take to commit it before it gives up
    /// its identity: it wipes its storage and stops. Also how long at most a starting node waits
    /// for the leader of an existing cluster whose members it hears before it locks a set of its own.
    /// </summary>
    public TimeSpan BootstrapTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long after a node was last heard on the control channel the bootstrap handshake
    /// still counts it: five discovery heartbeat intervals.
    /// </summary>
    public TimeSpan BootstrapPeerExpiry => DiscoveryHeartbeatInterval * 5;

    /// <summary>
    /// Gets how long a bootstrapping node listens on the control channel before it may lock a
    /// set: one and a half discovery heartbeat intervals, so that it hears every live node,
    /// members of an existing cluster included, at least once.
    /// </summary>
    public TimeSpan BootstrapListeningWindow => DiscoveryHeartbeatInterval * 1.5;

    /// <summary>
    /// Gets how long a leaving node waits to be removed before it gives up leaving. The node
    /// checks it with each discovery heartbeat, so it may wait up to one
    /// <see cref="DiscoveryHeartbeatInterval"/> longer.
    /// </summary>
    public TimeSpan LeaveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long a leader puts off its own snapshots for a node it is sending one to without
    /// that node making progress. Shorter than the default <see cref="StaleNodeTimeout"/>, so a
    /// node that dies during a transfer does not keep the log growing until it is removed, and long
    /// enough for a node to store a large snapshot, during which it answers nothing.
    /// </summary>
    public TimeSpan SnapshotHoldTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long a member may stay silent (no discovery heartbeat and no Raft answer reaching
    /// the leader) before the leader, with automatic membership, demotes it from voter to learner,
    /// or removes it if it is a learner. Must be longer than the longest election timeout and the
    /// discovery heartbeat interval; the spec's default is 30 s. Split-bootstrap detection
    /// uses it too: a node that has had no leader of its own incarnation for this long, while it
    /// sees the leader of another incarnation that its cluster would dissolve into, gives up its
    /// identity if it holds no data.
    /// </summary>
    public TimeSpan StaleNodeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long a client session may stay idle, in cluster time (the leaders' entry stamps),
    /// before every node expires it.
    /// </summary>
    public TimeSpan ClientSessionTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets how long after a proposal's last attempt ended with an unknown outcome the caller may
    /// still retry it with the same <see cref="ProposalId"/>. Once it passes, the proposal is
    /// settled: its client's floor moves past it, so a late copy of it is skipped. Must be shorter
    /// than <see cref="ClientSessionTimeout"/>, so that a retry within the window always finds its
    /// session.
    /// </summary>
    public TimeSpan ProposalRetryWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Throws if the timing cannot work: a non-positive value, an empty-or-inverted election range,
    /// a heartbeat interval not shorter than the shortest election timeout, a non-positive leave
    /// or snapshot hold timeout, a stale node timeout not longer than the longest election timeout and the discovery
    /// heartbeat interval, a non-positive client
    /// session timeout, or a proposal retry window that is not positive and shorter than the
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
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(BootstrapTimeout, TimeSpan.Zero, nameof(BootstrapTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaveTimeout, TimeSpan.Zero, nameof(LeaveTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SnapshotHoldTimeout, TimeSpan.Zero, nameof(SnapshotHoldTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StaleNodeTimeout, ElectionTimeoutMax, nameof(StaleNodeTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StaleNodeTimeout, DiscoveryHeartbeatInterval, nameof(StaleNodeTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ClientSessionTimeout, TimeSpan.Zero, nameof(ClientSessionTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ProposalRetryWindow, TimeSpan.Zero, nameof(ProposalRetryWindow));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ProposalRetryWindow, ClientSessionTimeout, nameof(ProposalRetryWindow));
    }
}
