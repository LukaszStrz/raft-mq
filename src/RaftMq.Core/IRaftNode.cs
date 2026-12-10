namespace RaftMq;

/// <summary>
/// A running Raft node: one member of a raft-mq cluster.
/// </summary>
/// <remarks>
/// The properties read the node's latest published state. They are safe to read from any thread,
/// and may already be stale when the caller looks at them. Disposing the node stops it at once,
/// without leaving the cluster, as if the process had stopped; it also disposes the node's
/// transport and storage.
/// </remarks>
public interface IRaftNode : IAsyncDisposable
{
    /// <summary>
    /// Gets the node's id.
    /// </summary>
    NodeId Id { get; }

    /// <summary>
    /// Gets the node's role.
    /// </summary>
    RaftRole Role { get; }

    /// <summary>
    /// Gets the leader of the current term if this node knows it, otherwise <see langword="null"/>.
    /// </summary>
    NodeId? LeaderId { get; }

    /// <summary>
    /// Gets the node's current term.
    /// </summary>
    long Term { get; }

    /// <summary>
    /// Gets the cluster configuration the node runs with.
    /// </summary>
    ClusterConfiguration Configuration { get; }

    /// <summary>
    /// Gets whether this node is the leader.
    /// </summary>
    bool IsLeader { get; }
}
