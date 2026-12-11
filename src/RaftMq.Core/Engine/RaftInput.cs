using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <summary>
/// An input to <see cref="RaftStateMachine.Step"/>: something that happened to the node.
/// </summary>
internal abstract record RaftInput
{
    private protected RaftInput()
    {
    }
}

/// <summary>
/// A Raft message from another node that passed the inbound envelope checks (protocol version,
/// cluster and incarnation).
/// </summary>
internal sealed record ReceivedMessage : RaftInput
{
    /// <summary>
    /// Creates a received message.
    /// </summary>
    /// <param name="from">The sender.</param>
    /// <param name="term">The sender's term, from the envelope.</param>
    /// <param name="body">The message body.</param>
    /// <exception cref="ArgumentException"><paramref name="from"/> is the all-zero node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="term"/> is negative.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="body"/> is null.</exception>
    public ReceivedMessage(NodeId from, long term, MessageBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(term);
        if (from == default)
        {
            throw new ArgumentException("The sender must be a valid node id.", nameof(from));
        }

        From = from;
        Term = term;
        Body = body;
    }

    /// <summary>
    /// Gets the sender.
    /// </summary>
    public NodeId From { get; }

    /// <summary>
    /// Gets the sender's term. The envelope guarantees it is not negative, but it can be any value
    /// up to <see cref="long.MaxValue"/>.
    /// </summary>
    public long Term { get; }

    /// <summary>
    /// Gets the message body.
    /// </summary>
    public MessageBody Body { get; }

    /// <summary>
    /// Creates the input for an accepted envelope.
    /// </summary>
    /// <param name="envelope">The envelope.</param>
    /// <returns>The input carrying the envelope's sender, term and body.</returns>
    public static ReceivedMessage FromEnvelope(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new ReceivedMessage(envelope.From, envelope.Term, envelope.Body);
    }
}

/// <summary>
/// Time has passed. The node loop steps a tick no later than
/// <see cref="RaftStateMachine.NextDeadline"/>; extra ticks are harmless.
/// </summary>
internal sealed record Tick : RaftInput
{
    private Tick()
    {
    }

    /// <summary>
    /// Gets the only tick instance.
    /// </summary>
    public static Tick Instance { get; } = new();
}

/// <summary>
/// A request to append an entry to the leader's log. A node that is not the leader ignores it; the
/// caller checks <see cref="RaftStateMachine.Role"/> first and reads the entry's index from
/// <see cref="StepResult.Log"/>.
/// </summary>
/// <param name="Kind">What the entry holds. <see cref="LogEntryKind.NoOp"/> is reserved for the engine.</param>
/// <param name="Payload">The entry's content.</param>
internal sealed record Propose(LogEntryKind Kind, ReadOnlyMemory<byte> Payload) : RaftInput;

/// <summary>
/// A read barrier on this node: the leader confirms its leadership with a quorum and fixes a read
/// index; a follower or learner asks the leader for one. The outcome comes back in
/// <see cref="StepResult.Reads"/>, in this step or a later one.
/// </summary>
/// <param name="RequestId">The read's id, unique on this node.</param>
internal sealed record ReadRequest(Guid RequestId) : RaftInput;

/// <summary>
/// The node's log is durable up to <paramref name="Index"/>, whose entry has <paramref name="Term"/>.
/// The node loop sends it after each storage write of <see cref="StepResult.Log"/>. A leader counts
/// its own log toward the commit quorum only up to this index.
/// </summary>
/// <param name="Index">The last durable index.</param>
/// <param name="Term">The term of the entry at <paramref name="Index"/>, to ignore a report about entries truncated since.</param>
internal sealed record LogPersisted(long Index, long Term) : RaftInput;

/// <summary>
/// A request to hand leadership to another voter. A node that is not the leader, or is already
/// transferring, ignores it; so does a leader with no other voter, or when
/// <paramref name="Target"/> is not one. The caller reads
/// <see cref="RaftStateMachine.TransferTarget"/> to see whether a transfer started and when it ends.
/// </summary>
/// <param name="Target">The voter to hand leadership to, or <see langword="null"/> for the most up-to-date voter.</param>
internal sealed record TransferLeadership(NodeId? Target) : RaftInput;

/// <summary>
/// The node stored a snapshot it took itself: the log drops the entries it covers. The node steps
/// it once <see cref="IRaftStorage.SaveSnapshotAsync"/> has completed.
/// </summary>
/// <param name="Snapshot">What the stored snapshot covers. It must be committed.</param>
internal sealed record CompactLog(SnapshotMetadata Snapshot) : RaftInput;

/// <summary>
/// The node formed or joined a cluster after discovering with no configuration: the configuration
/// becomes the base its log starts from. The node steps it once the configuration is stored, and
/// only while the machine has no configuration, log or snapshot.
/// </summary>
/// <param name="Configuration">The cluster's first configuration.</param>
internal sealed record InitializeConfiguration(ClusterConfiguration Configuration) : RaftInput;

/// <summary>
/// A request to the leader to change the membership by one server (dissertation §4.1). The caller
/// reads <see cref="RaftStateMachine.LastMembershipOutcome"/> right after the step, and waits for
/// <see cref="RaftStateMachine.CommittedConfiguration"/> to show the change.
/// </summary>
/// <param name="Node">The node to add or remove.</param>
/// <param name="Action">What to do with it.</param>
internal sealed record ChangeMembership(NodeId Node, MembershipAction Action) : RaftInput;

/// <summary>
/// A discovery message (<c>Announce</c> or <c>Heartbeat</c>) from <paramref name="Node"/> reached
/// the node. A leader answers a node whose removal committed with <c>Removed</c>. With
/// <see cref="RaftReplicationOptions.AutoMembership"/>, it also adds a node that is not a member
/// and not tombstoned as a learner, if it may change the configuration now, and promotes a learner
/// once it has caught up; a node it cannot add yet is added on one of its next heartbeats. Others
/// ignore it.
/// </summary>
/// <param name="Node">The node that sent the discovery message.</param>
internal sealed record NodeHeard(NodeId Node) : RaftInput;

/// <summary>
/// This node starts leaving the cluster gracefully (<see cref="RaftStateMachine.IsLeaving"/>). If
/// it leads, it hands leadership to another voter, or removes itself if that fails; otherwise the
/// node runtime broadcasts <c>Leave</c> and the leader removes it. The node is
/// <see cref="RaftStateMachine.IsRemoved"/> once its removal commits.
/// </summary>
internal sealed record StartLeave : RaftInput
{
    public static readonly StartLeave Instance = new();
}

/// <summary>
/// This node gives up leaving, as when its leave timed out. A removal already appended may still
/// commit.
/// </summary>
internal sealed record StopLeave : RaftInput
{
    public static readonly StopLeave Instance = new();
}

/// <summary>
/// A <c>Leave</c> message from <paramref name="Node"/> reached the node. A leader removes the node
/// (tombstoning its id) as soon as it may change the configuration, and answers a node whose
/// removal already committed with <c>Removed</c>. Others ignore it.
/// </summary>
/// <param name="Node">The node that leaves.</param>
internal sealed record LeaveHeard(NodeId Node) : RaftInput;

/// <summary>
/// The node heard the leader of another incarnation of its cluster name, whose set sorts before
/// its own (split bootstrap). A leader with no <see cref="LogEntryKind.Dissolve"/> entry
/// uncommitted, and not handing over leadership, appends one naming that incarnation and takes no
/// new commands until it commits; the node decides at the entry's log position, once applied, and
/// never steps this for an incarnation a rejected <c>Dissolve</c> already recorded. Others ignore it.
/// </summary>
/// <param name="OtherIncarnation">The incarnation of the other cluster.</param>
internal sealed record AppendDissolve(string OtherIncarnation) : RaftInput;

/// <summary>
/// A membership change the leader can make.
/// </summary>
internal enum MembershipAction
{
    /// <summary>
    /// Makes the node a voter: a node that is not a member is added as a learner first, and a
    /// learner is promoted once it has caught up.
    /// </summary>
    AddVoter,

    /// <summary>
    /// Removes the node, whether it is a voter or a learner.
    /// </summary>
    Remove,
}

/// <summary>
/// How the leader answered a <see cref="ChangeMembership"/>.
/// </summary>
internal enum MembershipOutcome
{
    /// <summary>
    /// The change is under way or already made: the caller waits for the committed configuration
    /// to show it.
    /// </summary>
    Accepted,

    /// <summary>The node is not the leader.</summary>
    NotLeader,

    /// <summary>
    /// Another configuration entry is not committed yet, the leader has not committed an entry of
    /// its term yet, or it is handing over leadership.
    /// </summary>
    ChangeInProgress,

    /// <summary>The node to add was removed before, and removed ids never return.</summary>
    Tombstoned,

    /// <summary>The node to remove is the only voter.</summary>
    LastVoter,
}
