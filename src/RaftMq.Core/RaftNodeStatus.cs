namespace RaftMq;

/// <summary>
/// A snapshot of a node's state for health checks and dashboards, from
/// <see cref="IRaftNode.GetStatus"/>.
/// </summary>
public sealed class RaftNodeStatus
{
    /// <summary>
    /// Creates a status snapshot.
    /// </summary>
    /// <param name="id">The node's id.</param>
    /// <param name="role">The node's role.</param>
    /// <param name="term">The node's current term.</param>
    /// <param name="leaderId">The leader the node knows, or <see langword="null"/>.</param>
    /// <param name="configuration">The cluster configuration the node runs with.</param>
    /// <param name="lastLogIndex">The index of the last entry in the node's log.</param>
    /// <param name="commitIndex">The highest index the node knows to be committed.</param>
    /// <param name="appliedIndex">The highest index the node has applied to its state machine.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public RaftNodeStatus(
        NodeId id,
        RaftRole role,
        long term,
        NodeId? leaderId,
        ClusterConfiguration configuration,
        long lastLogIndex,
        long commitIndex,
        long appliedIndex)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Id = id;
        Role = role;
        Term = term;
        LeaderId = leaderId;
        Configuration = configuration;
        LastLogIndex = lastLogIndex;
        CommitIndex = commitIndex;
        AppliedIndex = appliedIndex;
    }

    /// <summary>
    /// Gets the node's id.
    /// </summary>
    public NodeId Id { get; }

    /// <summary>
    /// Gets the node's role.
    /// </summary>
    public RaftRole Role { get; }

    /// <summary>
    /// Gets the node's current term.
    /// </summary>
    public long Term { get; }

    /// <summary>
    /// Gets the leader the node knows, or <see langword="null"/> if it knows none.
    /// </summary>
    public NodeId? LeaderId { get; }

    /// <summary>
    /// Gets the cluster configuration the node runs with.
    /// </summary>
    public ClusterConfiguration Configuration { get; }

    /// <summary>
    /// Gets the index of the last entry in the node's log, durable or not.
    /// </summary>
    public long LastLogIndex { get; }

    /// <summary>
    /// Gets the highest index the node knows to be committed.
    /// </summary>
    public long CommitIndex { get; }

    /// <summary>
    /// Gets the highest index the node has applied to its state machine. It trails
    /// <see cref="CommitIndex"/> while the applier works.
    /// </summary>
    public long AppliedIndex { get; }

    /// <summary>
    /// Gets whether the node leads a cluster that keeps a stale voter, one that has been silent for
    /// the stale node timeout, because demoting it would take the voter count below the minimum
    /// (<c>MinVoters</c>). Only the leader tracks stale members, so this is always
    /// <see langword="false"/> on other nodes, and with automatic membership off.
    /// </summary>
    public bool IsDegraded { get; init; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Id}: {Role} in term {Term}, leader {LeaderId?.ToString() ?? "unknown"}, log {LastLogIndex}, commit {CommitIndex}, applied {AppliedIndex}{(IsDegraded ? ", degraded" : string.Empty)}";
}
