using System.Collections.Immutable;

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
    /// <param name="splitBootstrapIncarnations">The incarnations of other clusters of the same name that a split bootstrap left beside this one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> or <paramref name="splitBootstrapIncarnations"/> is <see langword="null"/>.</exception>
    public RaftNodeStatus(
        NodeId id,
        RaftRole role,
        long term,
        NodeId? leaderId,
        ClusterConfiguration configuration,
        long lastLogIndex,
        long commitIndex,
        long appliedIndex,
        ImmutableSortedSet<string> splitBootstrapIncarnations)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(splitBootstrapIncarnations);
        Id = id;
        Role = role;
        Term = term;
        LeaderId = leaderId;
        Configuration = configuration;
        LastLogIndex = lastLogIndex;
        CommitIndex = commitIndex;
        AppliedIndex = appliedIndex;
        SplitBootstrapIncarnations = splitBootstrapIncarnations;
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
    /// Gets the incarnations of the other clusters of the same name that this cluster formed beside
    /// (a split bootstrap) and could not dissolve into, because application commands were applied
    /// first. Empty for a healthy cluster. A non-empty set means the cluster is unhealthy and an
    /// operator has to merge the clusters by hand. A member cut off from its own leader for the
    /// stale node timeout, while it hears the leader of a cluster its own gives way to, also lists
    /// that cluster here when it may hold data and so can't give up its identity on its own: it
    /// can't tell whether its cluster dissolved without it. It stops listing it once it hears its
    /// own leader again, unless the cluster recorded the split.
    /// </summary>
    public ImmutableSortedSet<string> SplitBootstrapIncarnations { get; }

    /// <summary>
    /// Gets whether the node leads a cluster that keeps a stale voter, one that has been silent for
    /// the stale node timeout, because demoting it would take the voter count below the minimum
    /// (<c>MinVoters</c>). Only the leader tracks stale members, so this is always
    /// <see langword="false"/> on other nodes, and with automatic membership off.
    /// </summary>
    public bool IsDegraded { get; init; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Id}: {Role} in term {Term}, leader {LeaderId?.ToString() ?? "unknown"}, log {LastLogIndex}, commit {CommitIndex}, applied {AppliedIndex}"
        + (IsDegraded ? ", degraded" : string.Empty)
        + (SplitBootstrapIncarnations.IsEmpty ? string.Empty : $", split from {string.Join(", ", SplitBootstrapIncarnations)}");
}
