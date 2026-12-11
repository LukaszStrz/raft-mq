namespace RaftMq.Engine;

/// <summary>
/// How the leader batches and pipelines log entries to each follower, when and in what pieces
/// snapshots are taken and sent, when a learner has caught up, whether the leader adds, promotes
/// and removes nodes on its own, and how few voters it keeps.
/// </summary>
internal sealed record RaftReplicationOptions
{
    /// <summary>
    /// Gets the default options.
    /// </summary>
    public static RaftReplicationOptions Default { get; } = new();

    /// <summary>
    /// Gets the largest total estimated size (<see cref="LogEntrySize.Estimate"/>) of the entries
    /// in one <c>AppendEntries</c>. The spec's default is 256 KiB. The leader refuses to append an
    /// entry larger than this, so every batch it builds fits.
    /// </summary>
    public int MaxBatchBytes { get; init; } = 256 * 1024;

    /// <summary>
    /// Gets how many <c>AppendEntries</c> carrying entries the leader may have unanswered per
    /// follower once that follower's log is known to match. A follower whose log position is still
    /// being probed gets one at a time.
    /// </summary>
    public int MaxInflightAppends { get; init; } = 8;

    /// <summary>
    /// Gets the largest number of snapshot bytes in one <c>InstallSnapshot</c>. The spec's default
    /// is 256 KiB.
    /// </summary>
    public int SnapshotChunkBytes { get; init; } = 256 * 1024;

    /// <summary>
    /// Gets how many entries the applier applies after the last snapshot before it takes a new one.
    /// </summary>
    public int SnapshotThresholdEntries { get; init; } = 10_000;

    /// <summary>
    /// Gets how many payload bytes the applier applies after the last snapshot before it takes a
    /// new one, whichever of this and <see cref="SnapshotThresholdEntries"/> comes first.
    /// </summary>
    public long SnapshotThresholdBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// Gets how many entries behind the commit index a learner's match index may be for the leader
    /// to count it as caught up and promote it. The spec's default is 100.
    /// </summary>
    public long PromotionLag { get; init; } = 100;

    /// <summary>
    /// Gets whether the leader adds the nodes it hears on the control channel as learners and
    /// promotes learners once they have caught up, on its own (<see cref="NodeHeard"/>). The spec's
    /// <c>AutoMembership</c>, on by default; with it off, only
    /// <see cref="ChangeMembership"/> changes the membership.
    /// </summary>
    public bool AutoMembership { get; init; } = true;

    /// <summary>
    /// Gets the voter count below which the leader never demotes a stale voter (spec: minimum size
    /// floor). The spec's default is 3, or the initial size if smaller: the builder caps it to the
    /// size of the configuration the node's bootstrap mode forms. A stale voter the floor keeps
    /// stays a voter, and the leader reports itself degraded.
    /// </summary>
    public int MinVoters { get; init; } = 3;

    /// <summary>
    /// Throws if a value cannot work.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBatchBytes, LogEntrySize.Overhead, nameof(MaxBatchBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInflightAppends, 1, nameof(MaxInflightAppends));
        ArgumentOutOfRangeException.ThrowIfLessThan(SnapshotChunkBytes, 1, nameof(SnapshotChunkBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(SnapshotThresholdEntries, 1, nameof(SnapshotThresholdEntries));
        ArgumentOutOfRangeException.ThrowIfLessThan(SnapshotThresholdBytes, 1, nameof(SnapshotThresholdBytes));
        ArgumentOutOfRangeException.ThrowIfNegative(PromotionLag, nameof(PromotionLag));
        ArgumentOutOfRangeException.ThrowIfLessThan(MinVoters, 1, nameof(MinVoters));
    }
}
