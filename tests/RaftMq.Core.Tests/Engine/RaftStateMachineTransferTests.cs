using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Leadership transfer (dissertation §3.10): the leader pauses proposals, catches the target up and
/// sends it <see cref="TimeoutNow"/>; the target starts an election at once.
/// </summary>
public sealed class RaftStateMachineTransferTests
{
    private static readonly TimeSpan Ms = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void Leader_sends_TimeoutNow_to_the_most_up_to_date_voter_when_it_holds_the_whole_log()
    {
        var (node, now) = Leader();
        node.Step(Ack(C, 1, 1), now);

        var result = node.Step(new TransferLeadership(null), now);

        node.TransferTarget.Should().Be(C, "C holds the whole log and B does not");
        result.Messages.Should().ContainSingle().Which.Should().Be(new OutboundMessage(C, 1, new TimeoutNow()));
        node.Role.Should().Be(RaftRole.Leader, "the leader keeps leading until the target's election");
    }

    [Fact]
    public void Ties_go_to_the_lowest_node_id()
    {
        var (node, now) = Leader();
        node.Step(Ack(C, 1, 1), now);
        node.Step(Ack(B, 1, 1), now);

        node.Step(new TransferLeadership(null), now);

        node.TransferTarget.Should().Be(B);
    }

    [Fact]
    public void Lagging_target_is_caught_up_first_and_gets_TimeoutNow_once_it_acknowledges_the_log()
    {
        var (node, now) = Leader();
        node.Step(Ack(B, 1, 1), now);
        node.Step(Ack(C, 1, 0), now);
        node.Step(new Propose(LogEntryKind.Command, new byte[] { 1 }), now);

        var start = node.Step(new TransferLeadership(C), now);

        node.TransferTarget.Should().Be(C);
        start.Messages.Should().NotContain(m => m.Body is TimeoutNow);

        node.Step(Ack(C, 1, 1), now).Messages.Should().NotContain(m => m.Body is TimeoutNow, "C still misses index 2");
        var caughtUp = node.Step(Ack(C, 1, 2), now);

        caughtUp.Messages.Should().ContainSingle(m => m.Body is TimeoutNow).Which.To.Should().Be(C);
        node.Step(Ack(C, 1, 2), now).Messages.Should().NotContain(m => m.Body is TimeoutNow, "it is sent once per heartbeat round");
    }

    [Fact]
    public void Lost_TimeoutNow_is_sent_again_at_the_next_heartbeat()
    {
        var (node, now) = Leader();
        node.Step(Ack(B, 1, 1), now);
        node.Step(new TransferLeadership(B), now);

        var heartbeat = node.Step(Tick.Instance, now + Timing.HeartbeatInterval);

        heartbeat.Messages.Should().ContainSingle(m => m.Body is TimeoutNow).Which.To.Should().Be(B);
    }

    [Fact]
    public void Leader_appends_no_proposals_during_a_transfer()
    {
        var (node, now) = Leader();
        node.Step(new TransferLeadership(B), now);
        var last = node.Log.LastIndex;

        var result = node.Step(new Propose(LogEntryKind.Command, new byte[] { 1 }), now);

        result.Log.Should().BeNull();
        node.Log.LastIndex.Should().Be(last);
    }

    [Fact]
    public void Transfer_that_does_not_finish_within_the_shortest_election_timeout_is_abandoned()
    {
        var (node, now) = Leader();
        node.Step(new TransferLeadership(C), now);
        var deadline = now + Timing.ElectionTimeoutMin;

        // B keeps answering, so CheckQuorum keeps the leader; C never does.
        node.Step(HeartbeatAck(B, 1), now + (500 * Ms));
        node.NextDeadline.Should().BeOnOrBefore(deadline);
        node.Step(Tick.Instance, deadline - TimeSpan.FromTicks(1));
        node.TransferTarget.Should().Be(C);

        node.Step(Tick.Instance, deadline);

        node.TransferTarget.Should().BeNull();
        node.Role.Should().Be(RaftRole.Leader);
        node.Step(new Propose(LogEntryKind.Command, new byte[] { 1 }), deadline).Log.Should().NotBeNull("proposals are taken again");
    }

    [Fact]
    public void Transfer_ends_when_the_target_election_makes_the_leader_step_down()
    {
        var (node, now) = Leader();
        node.Step(Ack(B, 1, 1), now);
        node.Step(new TransferLeadership(B), now);

        var result = node.Step(new ReceivedMessage(B, 2, new RequestVote(1, 1, PreVote: false, LeadershipTransfer: true)), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 2, null));
        node.TransferTarget.Should().BeNull();
        result.Messages.Should().ContainSingle().Which.Should().Be(new OutboundMessage(B, 2, new RequestVoteResult(VoteGranted: true, PreVote: false)));
    }

    [Fact]
    public void Request_is_ignored_by_a_follower_by_a_leader_already_transferring_and_for_a_target_that_is_not_another_voter()
    {
        var follower = Create(B);
        follower.Step(new TransferLeadership(null), T0);
        follower.TransferTarget.Should().BeNull();

        var (node, now) = Leader();
        foreach (var target in new[] { A, L, D })
        {
            node.Step(new TransferLeadership(target), now).IsEmpty.Should().BeTrue();
            node.TransferTarget.Should().BeNull();
        }

        node.Step(new TransferLeadership(B), now);
        node.Step(new TransferLeadership(C), now);
        node.TransferTarget.Should().Be(B, "the transfer in progress goes on");
    }

    [Fact]
    public void Single_voter_has_no_one_to_hand_over_to()
    {
        var node = Create(A, new ClusterConfiguration([A], [L], []));
        node.Step(Tick.Instance, node.NextDeadline);
        node.Role.Should().Be(RaftRole.Leader);

        node.Step(new TransferLeadership(null), node.NextDeadline);

        node.TransferTarget.Should().BeNull();
    }

    [Fact]
    public void Follower_starts_an_election_at_once_on_TimeoutNow_from_its_leader()
    {
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);

        var result = node.Step(new ReceivedMessage(A, 1, new TimeoutNow()), T0 + Ms);

        node.Status.Should().Be(new RaftStatus(RaftRole.Candidate, 2, null));
        node.VotedFor.Should().Be(B);
        result.Persist.Should().Be(new TermAndVote(2, B));
        var vote = new RequestVote(0, 0, PreVote: false, LeadershipTransfer: true);
        result.Messages.Should().BeEquivalentTo([new OutboundMessage(A, 2, vote), new OutboundMessage(C, 2, vote)]);
    }

    [Fact]
    public void TimeoutNow_from_another_node_or_term_is_ignored()
    {
        var node = Create(B, state: State(term: 2));
        node.Step(Heartbeat(A, 2), T0);

        node.Step(new ReceivedMessage(C, 2, new TimeoutNow()), T0).IsEmpty.Should().BeTrue("C is not the leader");
        node.Step(new ReceivedMessage(A, 1, new TimeoutNow()), T0).IsEmpty.Should().BeTrue("the term is stale");
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 2, A));

        var newer = node.Step(new ReceivedMessage(A, 3, new TimeoutNow()), T0);
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 3, null), "a higher term is adopted, but the sender is not known to lead it");
        newer.Messages.Should().BeEmpty();
    }

    [Fact]
    public void Leaving_follower_ignores_TimeoutNow()
    {
        // Two leaving voters would otherwise hand leadership back and forth for ever (seed 710450495).
        var node = Create(B);
        node.Step(Heartbeat(A, 1), T0);
        node.Step(StartLeave.Instance, T0);

        node.Step(new ReceivedMessage(A, 1, new TimeoutNow()), T0 + Ms).IsEmpty.Should().BeTrue();

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 1, A));
    }

    [Fact]
    public void Leader_does_not_pick_a_voter_it_heard_ask_to_leave()
    {
        var (node, now) = Leader();
        node.Step(Ack(B, 1, 1), now);
        node.Step(new LeaveHeard(B), now).Log.Should().BeNull("the leader's first entry is not committed yet");

        node.Step(new TransferLeadership(null), now);

        node.Configuration.IsVoter(B).Should().BeTrue();
        node.TransferTarget.Should().Be(C, "B is leaving, though its log is further ahead");
    }

    [Fact]
    public void Learner_ignores_TimeoutNow()
    {
        var node = Create(L, ThreeVotersOneLearner);
        node.Step(Heartbeat(A, 1), T0);

        node.Step(new ReceivedMessage(A, 1, new TimeoutNow()), T0);

        node.Status.Should().Be(new RaftStatus(RaftRole.Learner, 1, A));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Transfer_completes_within_one_election_timeout_in_a_healthy_cluster(int seed)
    {
        var cluster = new StateMachineCluster(Five(), seed);
        var leader = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 5; i++)
        {
            cluster.Propose(leader, [(byte)i]);
        }

        cluster.RunFor(Timing.HeartbeatInterval);
        var start = cluster.Now;

        var target = leader.Configuration.Voters.Last(v => v != leader.Self);
        cluster.Input(leader, new TransferLeadership(target));
        var next = cluster.RunUntilLeader(Timing.ElectionTimeoutMin, except: leader);

        next.Self.Should().Be(target);
        (cluster.Now - start).Should().BeLessThan(Timing.ElectionTimeoutMin);
        leader.Role.Should().Be(RaftRole.Follower);
        next.Log.LastIndex.Should().BeGreaterThanOrEqualTo(leader.Log.LastIndex, "the new leader holds every entry");
    }
}
