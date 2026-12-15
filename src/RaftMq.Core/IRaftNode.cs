using System.Diagnostics.CodeAnalysis;
using RaftMq.Discovery;

namespace RaftMq;

/// <summary>
/// A running Raft node: one member of a raft-mq cluster.
/// </summary>
/// <remarks>
/// The properties read the node's latest published state. They are safe to read from any thread,
/// and may already be stale when the caller looks at them. The events are raised on the thread
/// pool, one at a time and in the order the changes happened, never from the node's event loop,
/// so a handler may block or wait on <see cref="ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>; it delays only later events.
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
    /// The exception's <see cref="ProposalOutcomeUnknownException.ProposalId"/> names the proposal;
    /// retrying with it through <see cref="ProposeAsync(ReadOnlyMemory{byte}, ProposalId, CancellationToken)"/>
    /// within the proposal retry window (1 minute) never applies the command twice.
    /// </exception>
    /// <exception cref="RemoteApplyException">The command was forwarded, and the leader's <see cref="IStateMachine.ApplyAsync"/> threw for it.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call; nothing was proposed.</exception>
    /// <exception cref="ObjectDisposedException">The node is disposed.</exception>
    /// <exception cref="InvalidOperationException">The node stopped after a failure.</exception>
    /// <remarks>On the leader, any exception <see cref="IStateMachine.ApplyAsync"/> threw for the command is thrown as is.</remarks>
    [SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads", Justification = "The retry overload needs an id the caller only has after a failed call; the common call stays ProposeAsync(command).")]
    Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retries a proposal whose outcome is unknown, with the same id: the command is applied at most
    /// once, however many attempts reach the leader. If an earlier attempt was already applied, the
    /// call returns that attempt's result (or throws its exception) without applying again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Take <paramref name="proposalId"/> from the <see cref="ProposalOutcomeUnknownException"/> that
    /// an earlier call on this node threw, and pass the same command. A retry is safe until the
    /// proposal is <em>settled</em>: once an attempt returned its outcome, or once the proposal
    /// retry window (1 minute) passed after its last attempt ended. After that the node tells the
    /// cluster that the proposal is settled, and a late copy of it is skipped instead of applied.
    /// </para>
    /// <para>
    /// Ids belong to the node that issued them, for as long as it runs: a restarted node starts a
    /// new client with a fresh id, so ids from before the restart cannot be retried on it.
    /// </para>
    /// </remarks>
    /// <param name="command">The command of the earlier call. It is copied before the method returns.</param>
    /// <param name="proposalId">The id of the earlier call, from its <see cref="ProposalOutcomeUnknownException"/>.</param>
    /// <param name="cancellationToken">Stops waiting for the result. The command may still be applied.</param>
    /// <returns>The result <see cref="IStateMachine.ApplyAsync"/> returned for the command.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="proposalId"/> was not issued by this node since it started, or
    /// <paramref name="command"/> is too large to replicate.
    /// </exception>
    /// <exception cref="ProposalOutcomeUnknownException">
    /// As for <see cref="ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>; the exception carries
    /// <paramref name="proposalId"/>, and the caller may retry again. If the proposal is already
    /// settled, the exception's <see cref="ProposalOutcomeUnknownException.ProposalId"/> is
    /// <see langword="null"/>: retrying is no longer safe, and the outcome stays unknown.
    /// </exception>
    /// <exception cref="NotLeaderException">As for <see cref="ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.</exception>
    /// <exception cref="RemoteApplyException">As for <see cref="ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call; nothing was proposed.</exception>
    /// <exception cref="ObjectDisposedException">The node is disposed.</exception>
    /// <exception cref="InvalidOperationException">The node stopped after a failure.</exception>
    Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, ProposalId proposalId, CancellationToken cancellationToken);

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
    /// Leaves the cluster gracefully: the leader removes this node through the log, and once the
    /// removal commits the node wipes its storage and stops. Completes when the node has stopped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The node broadcasts <c>Leave</c> on the control channel until the leader removes it. If it
    /// is the leader, it first hands leadership to the most up-to-date voter, so the cluster keeps
    /// serving without waiting for an election timeout; if that fails, it removes itself, keeps
    /// leading until the removal commits and then steps down. The removed id is tombstoned and never
    /// returns: to rejoin, start a new node with a new id. A node that has not joined a cluster yet
    /// (it is still discovering) just wipes its storage and stops.
    /// </para>
    /// <para>
    /// The call is safe to repeat, and completes at once on a node that was already removed. Unlike
    /// <see cref="IAsyncDisposable.DisposeAsync"/>, which stops the node as if it crashed, leaving
    /// shrinks the cluster, so the remaining voters still have their majority. Dispose of the node
    /// afterwards as usual.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting. The leave goes on.</param>
    /// <returns>A task that completes once the node is removed from the cluster and has stopped.</returns>
    /// <exception cref="TimeoutException">
    /// The cluster did not remove the node within the leave timeout (10 seconds), for example
    /// because no leader is reachable. The node gave up leaving and still runs as a member; call
    /// again, or dispose of it. A leader that heard the node just before it gave up may still
    /// remove it within a few discovery heartbeats; the node then wipes its storage and stops.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The node is the only voter of its cluster, so there is no one to hand the cluster to; or the
    /// node stopped after a failure.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The node is disposed.</exception>
    Task LeaveAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads entries from this node's own log, for diagnostics and dashboards. The node does not
    /// ask the leader: the result shows what this node holds, committed or not.
    /// </summary>
    /// <remarks>
    /// The read runs on the node's event loop, so keep <paramref name="maxCount"/> small (a few
    /// hundred at most) on a busy node. Entries compacted into the snapshot are gone: a read from
    /// before <see cref="RaftLogPage.SnapshotIndex"/> starts right after it, and a read past
    /// <see cref="RaftLogPage.LastIndex"/> returns no entries.
    /// </remarks>
    /// <param name="fromIndex">The first index to read, 1 or more.</param>
    /// <param name="maxCount">The most entries to return, 1 or more.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The entries and the bounds of the log at the time of the read.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromIndex"/> or <paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The node is disposed.</exception>
    /// <exception cref="InvalidOperationException">The node stopped.</exception>
    Task<RaftLogPage> ReadLogAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default);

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

    /// <summary>
    /// Raised when the configuration in effect on this node (<see cref="Configuration"/>) changes.
    /// </summary>
    /// <remarks>
    /// A configuration entry takes effect on a node as soon as the node appends it, before it
    /// commits. If a new leader replaces the entry, the node goes back to the configuration before
    /// it, and the event is raised again.
    /// </remarks>
    event EventHandler<MembershipChangedEventArgs>? MembershipChanged;

    /// <summary>
    /// Makes a node a voter: the leader adds it as a learner, which receives the log without
    /// voting, and promotes it to voter once it has caught up. Completes when the configuration
    /// that makes the node a voter is committed, or at once if it already is.
    /// </summary>
    /// <remarks>
    /// The call is idempotent, so it is safe to call again after any failure: on a learner it
    /// only promotes, and on a voter it does nothing. The node must be running and reachable
    /// through the transport, and must not have been removed before (removed ids never return).
    /// Every membership change goes through the leader, one at a time. It is meant for manual
    /// mode (<see cref="RaftNodeBuilder.WithAutoMembership"/> off); with automatic membership the
    /// leader adds every node it hears on its own, but the call works too.
    /// </remarks>
    /// <param name="node">The node to add.</param>
    /// <param name="cancellationToken">Stops waiting. The change goes on.</param>
    /// <returns>A task that completes when the node is a voter of the committed configuration.</returns>
    /// <exception cref="ArgumentException"><paramref name="node"/> is the all-zero id.</exception>
    /// <exception cref="NotLeaderException">
    /// This node is not the leader, or stopped leading before the change committed. In the latter
    /// case the change may or may not take effect; call again on the new leader.
    /// </exception>
    /// <exception cref="MembershipChangeInProgressException">
    /// The leader is still committing another membership change, or the first entry of its term,
    /// or handing over leadership. Call again once that is done.
    /// </exception>
    /// <exception cref="InvalidOperationException"><paramref name="node"/> was removed from the cluster before.</exception>
    Task AddMemberAsync(NodeId node, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a voter or a learner from the cluster. Completes when the configuration without the
    /// node is committed, or at once if the node is not a member.
    /// </summary>
    /// <remarks>
    /// The call is idempotent, so it is safe to call again after any failure. The leader may
    /// remove itself: it keeps leading until the change commits, then steps down so that the
    /// remaining voters elect a new leader. The removed id is tombstoned and can never be added
    /// back. Once the change commits, the removed node is told: it wipes its storage and stops, and
    /// rejoins only as a new node with a new id.
    /// </remarks>
    /// <param name="node">The node to remove.</param>
    /// <param name="cancellationToken">Stops waiting. The change goes on.</param>
    /// <returns>A task that completes when the node is not a member of the committed configuration.</returns>
    /// <exception cref="ArgumentException"><paramref name="node"/> is the all-zero id.</exception>
    /// <exception cref="NotLeaderException">
    /// This node is not the leader, or stopped leading before the change committed. In the latter
    /// case the change may or may not take effect; call again on the new leader.
    /// </exception>
    /// <exception cref="MembershipChangeInProgressException">
    /// The leader is still committing another membership change, or the first entry of its term,
    /// or handing over leadership. Call again once that is done.
    /// </exception>
    /// <exception cref="InvalidOperationException"><paramref name="node"/> is the only voter.</exception>
    Task RemoveMemberAsync(NodeId node, CancellationToken cancellationToken = default);
}
