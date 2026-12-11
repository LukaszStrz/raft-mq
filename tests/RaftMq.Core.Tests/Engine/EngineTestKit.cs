using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Node ids, configurations, messages and shortcuts shared by the state machine tests.
/// </summary>
internal static class EngineTestKit
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly RaftTimingOptions Timing = RaftTimingOptions.Default;

    public static readonly NodeId A = NodeId.Parse("00000000000000000000000000000001");
    public static readonly NodeId B = NodeId.Parse("00000000000000000000000000000002");
    public static readonly NodeId C = NodeId.Parse("00000000000000000000000000000003");
    public static readonly NodeId D = NodeId.Parse("00000000000000000000000000000004");
    public static readonly NodeId E = NodeId.Parse("00000000000000000000000000000005");
    public static readonly NodeId L = NodeId.Parse("0000000000000000000000000000000f");

    public static readonly ClusterConfiguration ThreeVoters = new([A, B, C], [], []);
    public static readonly ClusterConfiguration ThreeVotersOneLearner = new([A, B, C], [L], []);

    public static readonly DateTimeOffset AfterMaxTimeout = T0 + Timing.ElectionTimeoutMax;

    private static readonly Guid TestClient = Guid.Parse("7e57c11e-0000-4000-8000-000000000001");
    private static long s_lastSequence;

    public static ClusterConfiguration Five() => new([A, B, C, D, E], [], []);

    public static RaftStorageState State(long term = 0, NodeId? votedFor = null, long lastLogIndex = 0, long lastLogTerm = 0) =>
        new(term, votedFor, 1, lastLogIndex, lastLogTerm, null, null, null);

    /// <summary>
    /// Creates a node. Without <paramref name="log"/>, the log is made up to match
    /// <paramref name="state"/>: every entry has the state's last log term.
    /// </summary>
    public static RaftStateMachine Create(
        NodeId self,
        ClusterConfiguration? configuration = null,
        RaftStorageState? state = null,
        Random? random = null,
        RaftTimingOptions? timing = null,
        IReadOnlyList<LogEntry>? log = null,
        RaftReplicationOptions? replication = null)
    {
        state ??= log is null ? State() : State(lastLogIndex: log.Count, lastLogTerm: log.Count == 0 ? 0 : log[^1].Term);
        log ??= [.. Enumerable.Range(1, (int)state.LastLogIndex).Select(i => Entry(i, state.LastLogTerm))];
        return new(self, configuration ?? ThreeVoters, timing ?? Timing, replication ?? RaftReplicationOptions.Default, random ?? new Random(1), state, log, T0);
    }

    /// <summary>
    /// Creates a node whose log holds one entry per term in <paramref name="terms"/>, at a current
    /// term no lower than the last of them.
    /// </summary>
    public static RaftStateMachine WithLog(NodeId self, long currentTerm, params long[] terms) =>
        Create(self, state: State(currentTerm, lastLogIndex: terms.Length, lastLogTerm: terms.Length == 0 ? 0 : terms[^1]), log: Entries(terms));

    /// <summary>
    /// Returns a command entry's payload as the node writes it: <paramref name="command"/> behind a
    /// session header with a new proposal id, for tests that step a node with <see cref="Propose"/>.
    /// </summary>
    public static byte[] CommandPayload(params byte[] command) =>
        new ProposalHeader(new ProposalId(TestClient, Interlocked.Increment(ref s_lastSequence)), 0).Prepend(command);

    public static LogEntry Entry(long index, long term, int payloadBytes = 0) =>
        new(index, term, LogEntryKind.Command, T0, new byte[payloadBytes]);

    public static LogEntry[] Entries(params long[] terms) =>
        [.. terms.Select((term, i) => Entry(i + 1, term))];

    /// <summary>
    /// Reports the step's log write as durable, as the node loop does, and returns the step that
    /// reported it.
    /// </summary>
    public static StepResult Persisted(RaftStateMachine node, StepResult result, DateTimeOffset now) =>
        result.Log is null
            ? StepResult.None
            : node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);

    public static ReceivedMessage Ack(NodeId from, long term, long matchIndex) =>
        new(from, term, new AppendEntriesResult(Success: true, MatchIndex: matchIndex, ConflictIndex: 0, ConflictTerm: 0));

    public static ReceivedMessage Reject(NodeId from, long term, long conflictIndex, long conflictTerm) =>
        new(from, term, new AppendEntriesResult(Success: false, MatchIndex: 0, ConflictIndex: conflictIndex, ConflictTerm: conflictTerm));

    public static ReceivedMessage Append(NodeId from, long term, long prevIndex, long prevTerm, long leaderCommit, params LogEntry[] entries) =>
        new(from, term, new AppendEntries(prevIndex, prevTerm, [.. entries], leaderCommit));

    /// <summary>
    /// Lets the node's election timer fire at <paramref name="now"/> (default: its deadline) and
    /// grants its PreVote from the other voters in id order until it becomes a candidate.
    /// </summary>
    /// <returns>The result of the step that started the real election.</returns>
    public static StepResult Campaign(RaftStateMachine node, DateTimeOffset? now = null)
    {
        var at = now ?? node.NextDeadline;
        var result = node.Step(Tick.Instance, at);
        node.Role.Should().Be(RaftRole.PreCandidate);

        foreach (var voter in node.Configuration.Voters)
        {
            if (node.Role != RaftRole.PreCandidate)
            {
                break;
            }

            if (voter != node.Self)
            {
                result = node.Step(PreVoteGrant(voter, node.CurrentTerm + 1), at);
            }
        }

        node.Role.Should().Be(RaftRole.Candidate);
        return result;
    }

    /// <summary>
    /// Makes node A of <see cref="ThreeVoters"/> leader of term 1 with B's vote.
    /// </summary>
    public static (RaftStateMachine Node, DateTimeOffset Now) Leader(RaftTimingOptions? timing = null, RaftReplicationOptions? replication = null)
    {
        var node = Create(A, timing: timing, replication: replication);
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 1, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);
        return (node, now);
    }

    public static ReceivedMessage Vote(NodeId from, long term, bool granted) =>
        new(from, term, new RequestVoteResult(granted, PreVote: false));

    public static ReceivedMessage PreVoteGrant(NodeId from, long term) =>
        new(from, term, new RequestVoteResult(VoteGranted: true, PreVote: true));

    public static ReceivedMessage PreVoteReject(NodeId from, long term) =>
        new(from, term, new RequestVoteResult(VoteGranted: false, PreVote: true));

    public static ReceivedMessage Heartbeat(NodeId from, long term) =>
        new(from, term, new AppendEntries(0, 0, [], 0));

    public static ReceivedMessage HeartbeatAck(NodeId from, long term) =>
        new(from, term, new AppendEntriesResult(Success: true, MatchIndex: 0, ConflictIndex: 0, ConflictTerm: 0));

    public static ReceivedMessage RequestVoteFrom(NodeId from, long term, long lastLogIndex = 0, long lastLogTerm = 0) =>
        new(from, term, new RequestVote(lastLogIndex, lastLogTerm, PreVote: false, LeadershipTransfer: false));

    public static ReceivedMessage PreVoteFrom(NodeId from, long term, long lastLogIndex = 0, long lastLogTerm = 0) =>
        new(from, term, new RequestVote(lastLogIndex, lastLogTerm, PreVote: true, LeadershipTransfer: false));

    /// <summary>
    /// Makes node A of <see cref="ThreeVoters"/> leader of term 1 with its no-op committed.
    /// </summary>
    public static (RaftStateMachine Node, DateTimeOffset Now) CommittedLeader()
    {
        var (node, now) = Leader();
        Commit(node, now);
        node.CommitIndex.Should().Be(1);
        return (node, now);
    }

    /// <summary>
    /// Makes the leader's log durable and has B acknowledge all of it, which commits it in any
    /// configuration where A and B are a majority.
    /// </summary>
    public static void Commit(RaftStateMachine node, DateTimeOffset now)
    {
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        node.Step(Ack(B, node.CurrentTerm, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(node.Log.LastIndex);
    }

    /// <summary>
    /// Returns a configuration entry holding <paramref name="configuration"/>.
    /// </summary>
    public static LogEntry ConfigurationEntry(long index, long term, ClusterConfiguration configuration) =>
        new(index, term, LogEntryKind.Configuration, T0, ConfigurationPayload.Encode(configuration));
}
