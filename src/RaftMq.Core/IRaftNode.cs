using RaftMq.Discovery;

namespace RaftMq;

/// <summary>
/// A running Raft node: one member of a raft-mq cluster.
/// </summary>
/// <remarks>
/// The properties read the node's latest published state. They are safe to read from any thread,
/// and may already be stale when the caller looks at them. The events are raised on the thread
/// pool, one at a time and in the order the changes happened, never from the node's event loop,
/// so a handler may block or wait on <see cref="ProposeAsync"/>; it delays only later events.
/// Disposing the node stops it at once,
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

    /// <summary>
    /// Gets the other nodes this node has heard on the cluster's control channel, ordered by id,
    /// whether or not they are members. Each read returns a new snapshot; a node stays in it after
    /// it goes silent, so check <see cref="DiscoveredNode.LastSeen"/>.
    /// </summary>
    IReadOnlyList<DiscoveredNode> DiscoveredNodes { get; }

    /// <summary>
    /// Replicates <paramref name="command"/> through the cluster and returns the result of applying
    /// it with <see cref="IStateMachine.ApplyAsync"/> on this node, once it is committed and applied.
    /// A node that is not the leader forwards the command to the leader it knows and returns the
    /// result of applying it on the leader; this node may not have applied it yet. Forwarding can be
    /// turned off with <see cref="RaftNodeBuilder.WithProposalForwarding"/>.
    /// </summary>
    /// <param name="command">The command, opaque to the engine. It is copied before the method returns.</param>
    /// <param name="cancellationToken">Stops waiting for the result. The command may still be applied.</param>
    /// <returns>The result <see cref="IStateMachine.ApplyAsync"/> returned for the command.</returns>
    /// <exception cref="NotLeaderException">
    /// This node is not the leader and forwarding is off, or no leader is known, or the node the
    /// command was forwarded to was not the leader. The command was not proposed.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="command"/> is too large to replicate.</exception>
    /// <exception cref="ProposalOutcomeUnknownException">
    /// The wait was cancelled, the node lost leadership or stopped before the command was applied,
    /// or a forwarded command got no answer from its leader (the leader changed, rejected it, or did
    /// not answer within two maximum election timeouts): the command may or may not be applied.
    /// </exception>
    /// <exception cref="RemoteApplyException">The command was forwarded, and the leader's <see cref="IStateMachine.ApplyAsync"/> threw for it.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call; nothing was proposed.</exception>
    /// <exception cref="ObjectDisposedException">The node is disposed.</exception>
    /// <exception cref="InvalidOperationException">The node stopped after a failure.</exception>
    /// <remarks>On the leader, any exception <see cref="IStateMachine.ApplyAsync"/> threw for the command is thrown as is.</remarks>
    Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until this node's state machine reflects every command committed before the call, so
    /// that a read of the local state after it is linearizable. Works on the leader, followers and
    /// learners.
    /// </summary>
    /// <remarks>
    /// This is the ReadIndex scheme: the leader takes its commit index once it has committed an
    /// entry of its current term, confirms that it still leads with a round of heartbeats answered
    /// by a majority of voters, and the node then waits until it has applied up to that index. A
    /// follower or learner asks the leader for the index. No clocks are involved. Commands applied
    /// after the barrier may also be visible to the read.
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes once the local state is current.</returns>
    /// <exception cref="NotLeaderException">
    /// No leader confirmed the read: this node is a follower with no known leader, or the leader
    /// changed or lost its majority. Try again later, or on the leader the exception names.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The node is disposed.</exception>
    /// <exception cref="InvalidOperationException">The node stopped after a failure.</exception>
    Task ReadBarrierAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a snapshot of the node's state for health checks and dashboards.
    /// </summary>
    /// <returns>The node's status. Its values are read one by one and may be slightly out of step.</returns>
    RaftNodeStatus GetStatus();

    /// <summary>
    /// Raised when the leader this node knows changes, including to none.
    /// </summary>
    event EventHandler<LeaderChangedEventArgs>? LeaderChanged;

    /// <summary>
    /// Raised when this node's role changes.
    /// </summary>
    event EventHandler<RoleChangedEventArgs>? RoleChanged;
}
