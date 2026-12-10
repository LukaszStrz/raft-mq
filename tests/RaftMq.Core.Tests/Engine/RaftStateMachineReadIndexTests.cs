using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// ReadIndex (dissertation §6.4): the leader confirms a read index with a majority before it
/// answers, only after committing an entry of its term, and a deposed leader never confirms one.
/// </summary>
public sealed class RaftStateMachineReadIndexTests
{
    private static readonly Guid Read1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Read2 = Guid.Parse("00000000-0000-0000-0000-000000000002");

    [Fact]
    public void Leader_waits_for_the_first_commit_of_its_term_before_it_starts_a_read()
    {
        var (node, now) = Leader();

        var result = node.Step(new ReadRequest(Read1), now);

        result.Reads.Should().BeEmpty();
        result.Messages.Should().BeEmpty("no read round starts before the no-op commits");
        node.ReadRound.Should().Be(0);

        PersistLog(node, now);
        result = node.Step(Ack(B, 1, 1), now);

        node.CommitIndex.Should().Be(1);
        node.ReadRound.Should().Be(1);
        ReadRounds(result).Should().BeEquivalentTo([(B, 1L), (C, 1L)], "each other voter gets a heartbeat of the new round");
        result.Reads.Should().BeEmpty("the round is not confirmed yet");

        result = node.Step(RoundAck(C, 1, 1), now);

        result.Reads.Should().Equal(new ReadResult(Read1, 1));
    }

    [Fact]
    public void Answer_to_a_request_sent_before_the_read_does_not_confirm_it()
    {
        var (node, now) = CommittedLeader();

        node.Step(new ReadRequest(Read1), now);
        var result = node.Step(RoundAck(B, 1, 0), now);
        result.Reads.Should().BeEmpty();

        result = node.Step(RoundAck(B, 1, 1), now);
        result.Reads.Should().Equal(new ReadResult(Read1, 1));
    }

    [Fact]
    public void Read_index_is_the_commit_index_when_the_read_arrived()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ReadRequest(Read1), now);

        Persisted(node, node.Step(new Propose(LogEntryKind.Command, new byte[] { 1 }), now), now);
        node.Step(Ack(B, 1, 2), now);
        node.CommitIndex.Should().Be(2);

        var result = node.Step(RoundAck(C, 1, 1), now);

        result.Reads.Should().Equal(new ReadResult(Read1, 1));
    }

    [Fact]
    public void Reads_started_in_one_step_share_a_round_and_later_reads_need_a_later_round()
    {
        var (node, now) = Leader();
        node.Step(new ReadRequest(Read1), now);
        node.Step(new ReadRequest(Read2), now);
        PersistLog(node, now);
        node.Step(Ack(B, 1, 1), now);
        node.ReadRound.Should().Be(1, "both reads waited for the no-op and start together");

        var third = Guid.NewGuid();
        node.Step(new ReadRequest(third), now);
        node.ReadRound.Should().Be(2);

        node.Step(RoundAck(B, 1, 1), now).Reads.Should().Equal(new ReadResult(Read1, 1), new ReadResult(Read2, 1));
        node.Step(RoundAck(C, 1, 2), now).Reads.Should().Equal(new ReadResult(third, 1));
    }

    [Fact]
    public void Leader_answers_a_follower_after_the_round_is_confirmed()
    {
        var (node, now) = CommittedLeader();

        var result = node.Step(new ReceivedMessage(C, 1, new ReadIndex(Read1)), now);
        result.Messages.Should().NotContain(m => m.Body is ReadIndexResult);

        result = node.Step(RoundAck(B, 1, 1), now);

        result.Messages.Should().ContainSingle(m => m.Body is ReadIndexResult)
            .Which.Should().Be(new OutboundMessage(C, 1, new ReadIndexResult(Read1, Success: true, CommitIndex: 1)));
        result.Reads.Should().BeEmpty("the read is the follower's");
    }

    [Fact]
    public void Deposed_leader_fails_its_reads_when_it_learns_of_a_newer_term()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ReadRequest(Read1), now);
        node.Step(new ReceivedMessage(C, 1, new ReadIndex(Read2)), now);

        // B moved on to term 2 and answers the read round with its term instead of the echo.
        var result = node.Step(RoundAck(B, 2, 0), now);

        node.Role.Should().Be(RaftRole.Follower);
        result.Reads.Should().Equal(new ReadResult(Read1, null));
        result.Messages.Should().ContainSingle(m => m.Body is ReadIndexResult)
            .Which.Should().Be(new OutboundMessage(C, 2, new ReadIndexResult(Read2, Success: false, CommitIndex: 0)));

        // A late echo of the old round confirms nothing.
        node.Step(RoundAck(C, 1, 1), now).Reads.Should().BeEmpty();
    }

    [Fact]
    public void Deposed_leader_cut_off_from_the_majority_never_confirms_and_fails_on_check_quorum()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ReadRequest(Read1), now);

        var t = now;
        var reads = new List<ReadResult>();
        while (node.Role == RaftRole.Leader)
        {
            t += Timing.HeartbeatInterval;
            reads.AddRange(node.Step(Tick.Instance, t).Reads);
        }

        reads.Should().Equal(new ReadResult(Read1, null));
    }

    [Fact]
    public void Single_voter_confirms_reads_alone()
    {
        var node = Create(A, new ClusterConfiguration([A], [], []));
        var now = node.NextDeadline;
        Persisted(node, node.Step(Tick.Instance, now), now);
        node.CommitIndex.Should().Be(1);

        var result = node.Step(new ReadRequest(Read1), now);

        result.Reads.Should().Equal(new ReadResult(Read1, 1));
        result.Messages.Should().BeEmpty();
    }

    [Fact]
    public void Learner_echo_does_not_count_toward_the_majority()
    {
        var node = Create(A, ThreeVotersOneLearner);
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 1, granted: true), now);
        PersistLog(node, now);
        node.Step(Ack(B, 1, 1), now);

        var result = node.Step(new ReadRequest(Read1), now);
        ReadRounds(result).Select(r => r.To).Should().BeEquivalentTo([B, C], "the round goes to voters only");

        node.Step(RoundAck(L, 1, 1), now).Reads.Should().BeEmpty();
        node.Step(RoundAck(C, 1, 1), now).Reads.Should().Equal(new ReadResult(Read1, 1));
    }

    [Fact]
    public void Follower_echoes_the_read_round()
    {
        var node = Create(B);

        var result = node.Step(new ReceivedMessage(A, 1, new AppendEntries(0, 0, [], 0) { ReadRound = 7 }), T0);

        result.Messages.Should().ContainSingle()
            .Which.Body.Should().BeOfType<AppendEntriesResult>()
            .Which.ReadRound.Should().Be(7);
    }

    [Fact]
    public void Follower_asks_the_leader_and_reports_its_answer()
    {
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);

        var result = node.Step(new ReadRequest(Read1), T0);
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new ReadIndex(Read1)));

        node.Step(new ReceivedMessage(C, 1, new ReadIndexResult(Read1, Success: true, CommitIndex: 5)), T0)
            .Reads.Should().BeEmpty("only the leader that was asked answers");

        node.Step(new ReceivedMessage(A, 1, new ReadIndexResult(Read1, Success: true, CommitIndex: 5)), T0)
            .Reads.Should().Equal(new ReadResult(Read1, 5));
        node.Step(new ReceivedMessage(A, 1, new ReadIndexResult(Read1, Success: true, CommitIndex: 5)), T0)
            .Reads.Should().BeEmpty("a duplicate answer is ignored");
    }

    [Fact]
    public void Follower_reports_a_refused_read_as_failed()
    {
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);
        node.Step(new ReadRequest(Read1), T0);

        node.Step(new ReceivedMessage(A, 1, new ReadIndexResult(Read1, Success: false, CommitIndex: 0)), T0)
            .Reads.Should().Equal(new ReadResult(Read1, null));
    }

    [Fact]
    public void Follower_without_a_leader_fails_the_read_at_once()
    {
        var node = Create(B);

        var result = node.Step(new ReadRequest(Read1), T0);

        result.Reads.Should().Equal(new ReadResult(Read1, null));
        result.Messages.Should().BeEmpty();
    }

    [Fact]
    public void Follower_fails_the_read_when_the_leader_changes()
    {
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);
        node.Step(new ReadRequest(Read1), T0);

        node.Step(Heartbeat(C, 2), T0).Reads.Should().Equal(new ReadResult(Read1, null));
    }

    [Fact]
    public void Follower_asks_again_when_no_answer_comes()
    {
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);
        node.Step(new ReadRequest(Read1), T0);
        var resend = T0 + Timing.ElectionTimeoutMax;

        node.Step(Heartbeat(A, 1), resend - TimeSpan.FromTicks(1)).Messages.Should().NotContain(m => m.Body is ReadIndex);
        node.NextDeadline.Should().Be(resend);

        node.Step(Tick.Instance, resend).Messages.Should().Equal(new OutboundMessage(A, 1, new ReadIndex(Read1)));
    }

    [Fact]
    public void Node_that_does_not_lead_refuses_a_read_index_request()
    {
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);

        var result = node.Step(new ReceivedMessage(C, 1, new ReadIndex(Read1)), T0);

        result.Messages.Should().Equal(new OutboundMessage(C, 1, new ReadIndexResult(Read1, Success: false, CommitIndex: 0)));
    }

    [Fact]
    public void Leader_refuses_a_read_index_request_from_an_older_term()
    {
        var (node, now) = CommittedLeader();

        var result = node.Step(new ReceivedMessage(C, 0, new ReadIndex(Read1)), now);

        result.Messages.Should().ContainSingle(m => m.Body is ReadIndexResult)
            .Which.Should().Be(new OutboundMessage(C, 1, new ReadIndexResult(Read1, Success: false, CommitIndex: 0)));
    }

    /// <summary>
    /// Makes A leader of term 1 with its no-op committed by B.
    /// </summary>
    private static (RaftStateMachine Node, DateTimeOffset Now) CommittedLeader()
    {
        var (node, now) = Leader();
        PersistLog(node, now);
        node.Step(Ack(B, 1, 1), now);
        node.CommitIndex.Should().Be(1);
        return (node, now);
    }

    private static void PersistLog(RaftStateMachine node, DateTimeOffset now) =>
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);

    private static ReceivedMessage RoundAck(NodeId from, long term, long round) =>
        new(from, term, new AppendEntriesResult(Success: true, MatchIndex: 1, ConflictIndex: 0, ConflictTerm: 0) { ReadRound = round });

    private static IEnumerable<(NodeId To, long Round)> ReadRounds(StepResult result) =>
        result.Messages.Where(m => m.Body is AppendEntries { ReadRound: > 0 }).Select(m => (m.To, ((AppendEntries)m.Body).ReadRound));
}
