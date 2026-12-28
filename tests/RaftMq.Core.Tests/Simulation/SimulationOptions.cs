using RaftMq.Engine;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// A rule the harness breaks on purpose, to prove that its invariants catch the bug.
/// </summary>
public enum BrokenRule
{
    /// <summary>
    /// Nothing is broken.
    /// </summary>
    None,

    /// <summary>
    /// Nodes send every message at once instead of waiting for the storage writes it depends on,
    /// so a follower acknowledges entries it has not stored yet.
    /// </summary>
    SkipDurabilityBarrier,

    /// <summary>
    /// A restarted node comes back with an empty disk under its old id, as if it had kept its
    /// state in memory, so it forgets its vote and the entries it acknowledged.
    /// </summary>
    DiskLostOnRestart,

    /// <summary>
    /// A read barrier returns at once and reads the node's local state, which may miss writes a
    /// newer leader committed.
    /// </summary>
    StaleReads,

    /// <summary>
    /// Nodes apply every command entry, ignoring the client sessions' decision to skip a duplicate
    /// or a command at or below its client's floor.
    /// </summary>
    NoDeduplication,

    /// <summary>
    /// Leaders demote stale voters down to one voter, ignoring the <c>MinVoters</c> floor.
    /// </summary>
    NoMinVotersFloor,
}

/// <summary>
/// What one simulation run does. Everything random in the run is drawn from <see cref="Seed"/>.
/// </summary>
internal sealed record SimulationOptions(int Seed)
{
    /// <summary>
    /// Gets the number of initial voters, or <see langword="null"/> to draw 3 to 7 from the seed.
    /// </summary>
    public int? NodeCount { get; init; }

    /// <summary>
    /// Gets the number of nodes that run but start outside the configuration, for leaders to add
    /// on their own (automatic membership) or when the run asks them to, or <see langword="null"/>
    /// to draw 1 or 2 from the seed.
    /// </summary>
    public int? SpareNodes { get; init; }

    /// <summary>
    /// Gets how long, in simulated time, faults, crashes and partitions are injected.
    /// </summary>
    public TimeSpan ChaosDuration { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Gets how long, in simulated time, the healed cluster may take to elect a leader and apply
    /// one more command on every node.
    /// </summary>
    public TimeSpan RecoveryLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how many crashes per second of simulated time the chaos phase injects, on average.
    /// </summary>
    public double CrashesPerSecond { get; init; } = 1;

    /// <summary>
    /// Gets the longest time a crashed node stays down. Each downtime is drawn between 10 ms and this.
    /// </summary>
    public TimeSpan MaxDowntime { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets the clock step. Every step delivers due messages, completes due disk writes and fires
    /// due timers on every node.
    /// </summary>
    public TimeSpan Step { get; init; } = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Gets the engine timers. They are shorter than the defaults, as in the Raft paper, so a run
    /// sees many elections; the network and disk delays are scaled to match.
    /// </summary>
    public RaftTimingOptions Timing { get; init; } = new()
    {
        ElectionTimeoutMin = TimeSpan.FromMilliseconds(300),
        ElectionTimeoutMax = TimeSpan.FromMilliseconds(600),
        HeartbeatInterval = TimeSpan.FromMilliseconds(50),
        DiscoveryHeartbeatInterval = TimeSpan.FromMilliseconds(200),
        StaleNodeTimeout = TimeSpan.FromSeconds(10),
        SnapshotHoldTimeout = TimeSpan.FromSeconds(1),
        ClientSessionTimeout = TimeSpan.FromSeconds(2),
        ProposalRetryWindow = TimeSpan.FromSeconds(1),
    };

    /// <summary>
    /// Gets the replication limits. Snapshots are taken every few entries and sent in small chunks,
    /// so a run compacts often and a node that was down or cut off catches up by snapshot.
    /// Automatic membership is on, as by default: leaders add every node they hear.
    /// </summary>
    public RaftReplicationOptions Replication { get; init; } = new()
    {
        SnapshotThresholdEntries = 25,
        SnapshotChunkBytes = 64,
    };

    /// <summary>
    /// Gets whether the run starts two clusters of the same name on disjoint sets (a split
    /// bootstrap), cut off from each other for a while, one of them sometimes without commands,
    /// and checks that the split is detected and resolved or reported.
    /// </summary>
    public bool SplitBootstrap { get; init; }

    /// <summary>
    /// Gets the rule the run breaks on purpose.
    /// </summary>
    public BrokenRule BrokenRule { get; init; }

    /// <summary>
    /// Gets whether the run is a slow broker outage: every <see cref="OutageInterval"/> one more
    /// node loses the broker (every link to and from it is cut) until none is left, and the
    /// application never changes the membership and the network never partitions otherwise. The
    /// checker then also holds the voter count to the <c>MinVoters</c> floor.
    /// </summary>
    public bool SlowOutage { get; init; }

    /// <summary>
    /// Gets how long a slow outage waits before cutting off the next node: long enough for the
    /// leader to demote and then remove the one cut off before.
    /// </summary>
    public TimeSpan OutageInterval { get; init; } = TimeSpan.FromSeconds(5);
}
