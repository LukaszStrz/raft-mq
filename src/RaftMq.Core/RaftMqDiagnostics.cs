namespace RaftMq;

/// <summary>
/// The names raft-mq reports metrics and traces under, for telemetry setup such as OpenTelemetry's
/// <c>AddMeter</c> and <c>AddSource</c>.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="MeterName"/> meter has these instruments. Every measurement carries the tags
/// <c>raftmq.cluster</c> (the cluster name) and <c>raftmq.node</c> (the node's id).
/// </para>
/// <list type="table">
/// <listheader><term>Instrument</term><description>Meaning</description></listheader>
/// <item><term><c>raftmq.node.term</c> (gauge)</term><description>The node's current term.</description></item>
/// <item><term><c>raftmq.node.role</c> (gauge)</term><description>1 for the node's role and 0 for the others, tagged <c>raftmq.role</c> (<c>follower</c>, <c>pre_candidate</c>, <c>candidate</c>, <c>leader</c>, <c>learner</c>).</description></item>
/// <item><term><c>raftmq.log.commit_index</c> (gauge)</term><description>The highest index the node knows to be committed.</description></item>
/// <item><term><c>raftmq.log.applied_index</c> (gauge)</term><description>The highest index the node has applied.</description></item>
/// <item><term><c>raftmq.log.last_index</c> (gauge)</term><description>The index of the last entry in the node's log.</description></item>
/// <item><term><c>raftmq.log.entries</c> (gauge)</term><description>The number of entries in the log after the snapshot.</description></item>
/// <item><term><c>raftmq.messages.sent</c> (counter)</term><description>Messages handed to the transport, tagged <c>raftmq.message.type</c>.</description></item>
/// <item><term><c>raftmq.messages.received</c> (counter)</term><description>Messages of this cluster received from other nodes, tagged <c>raftmq.message.type</c>.</description></item>
/// <item><term><c>raftmq.messages.dropped</c> (counter)</term><description>Messages dropped, tagged <c>raftmq.drop.reason</c> and, where known, <c>raftmq.message.type</c>.</description></item>
/// <item><term><c>raftmq.elections</c> (counter)</term><description>Elections the node started as a candidate.</description></item>
/// <item><term><c>raftmq.proposal.duration</c> (histogram, seconds)</term><description>Time from a proposal to its outcome, tagged <c>raftmq.proposal.outcome</c> (<c>applied</c>, <c>failed</c>, <c>not_leader</c>, <c>unknown</c>).</description></item>
/// </list>
/// <para>
/// The <see cref="ActivitySourceName"/> source starts a <c>raftmq.propose</c> activity per
/// proposal, from the call until its outcome, with the events <c>raftmq.forwarded</c>,
/// <c>raftmq.appended</c> and <c>raftmq.committed</c>; a leader starts a
/// <c>raftmq.propose.forwarded</c> activity for each proposal another node forwards to it.
/// </para>
/// </remarks>
public static class RaftMqDiagnostics
{
    /// <summary>
    /// The name of the meter that nodes report their metrics to.
    /// </summary>
    public const string MeterName = "RaftMq";

    /// <summary>
    /// The name of the activity source that traces proposals.
    /// </summary>
    public const string ActivitySourceName = "RaftMq";
}
