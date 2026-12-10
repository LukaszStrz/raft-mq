using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// CheckQuorum (dissertation §6.2): a leader that has not heard from a majority of voters within
/// the shortest election timeout steps down.
/// </summary>
public sealed class RaftStateMachineCheckQuorumTests
{
    [Fact]
    public void Leader_without_answers_steps_down_one_shortest_election_timeout_after_its_election()
    {
        var (node, now) = Leader();
        var limit = now + Timing.ElectionTimeoutMin;

        node.Step(Tick.Instance, limit - TimeSpan.FromTicks(1));
        node.Role.Should().Be(RaftRole.Leader);
        node.NextDeadline.Should().BeOnOrBefore(limit);

        var result = node.Step(Tick.Instance, limit);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 1, null));
        node.VotedFor.Should().Be(A, "stepping down keeps the term and vote");
        result.Persist.Should().BeNull();
        result.StatusChanged.Should().Be(node.Status);
        result.Messages.Should().BeEmpty();
        node.NextDeadline.Should().BeOnOrAfter(limit + Timing.ElectionTimeoutMin);
    }

    [Fact]
    public void Leader_deadline_is_the_quorum_deadline_when_it_comes_before_the_next_heartbeat()
    {
        var (node, now) = Leader();

        node.NextDeadline.Should().Be(now + Timing.HeartbeatInterval);

        var t = now;
        while (t + Timing.HeartbeatInterval < now + Timing.ElectionTimeoutMin)
        {
            t += Timing.HeartbeatInterval;
            node.Step(Tick.Instance, t);
        }

        node.NextDeadline.Should().Be(now + Timing.ElectionTimeoutMin);
    }

    [Fact]
    public void Answer_from_a_majority_keeps_the_leader_for_another_shortest_timeout()
    {
        var (node, now) = Leader();
        var answered = now + TimeSpan.FromMilliseconds(500);
        node.Step(HeartbeatAck(C, 1), answered);

        node.Step(Tick.Instance, answered + Timing.ElectionTimeoutMin - TimeSpan.FromTicks(1));
        node.Role.Should().Be(RaftRole.Leader);

        node.Step(Tick.Instance, answered + Timing.ElectionTimeoutMin);
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Leader_of_five_needs_answers_from_two_other_voters()
    {
        var node = Create(A, Five());
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 1, granted: true), now);
        node.Step(Vote(C, 1, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);

        // Only D keeps answering: A and D are two of five.
        for (var t = now; t <= now + Timing.ElectionTimeoutMax; t += Timing.HeartbeatInterval)
        {
            node.Step(HeartbeatAck(D, 1), t);
            node.Step(Tick.Instance, t);
        }

        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Answers_from_learners_outsiders_or_old_terms_do_not_count()
    {
        var node = Create(A, ThreeVotersOneLearner, State(term: 1));
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 2, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);

        for (var t = now; t <= now + Timing.ElectionTimeoutMax; t += Timing.HeartbeatInterval)
        {
            node.Step(HeartbeatAck(L, 2), t);
            node.Step(HeartbeatAck(D, 2), t);
            node.Step(HeartbeatAck(C, 1), t);
            node.Step(Tick.Instance, t);
        }

        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Voter_that_did_not_vote_counts_once_it_answers()
    {
        var (node, now) = Leader();

        for (var t = now; t < now + (Timing.ElectionTimeoutMax * 3); t += Timing.HeartbeatInterval)
        {
            node.Step(HeartbeatAck(C, 1), t);
            node.Step(Tick.Instance, t);
        }

        node.Role.Should().Be(RaftRole.Leader);
    }

    [Fact]
    public void Single_voter_leader_never_steps_down()
    {
        var node = Create(A, new ClusterConfiguration([A], [L], []));
        node.Step(Tick.Instance, node.NextDeadline);
        node.Role.Should().Be(RaftRole.Leader);

        node.Step(Tick.Instance, T0 + (Timing.ElectionTimeoutMax * 10));

        node.Role.Should().Be(RaftRole.Leader);
    }

    [Fact]
    public void Leader_that_stepped_down_does_not_count_old_answers_after_a_new_election()
    {
        var (node, now) = Leader();
        node.Step(HeartbeatAck(C, 1), now);
        var down = now + Timing.ElectionTimeoutMin;
        node.Step(Tick.Instance, down);
        node.Role.Should().Be(RaftRole.Follower);

        var again = node.NextDeadline;
        Campaign(node, again);
        node.Step(Vote(C, 2, granted: true), again);
        node.Role.Should().Be(RaftRole.Leader);

        node.Step(Tick.Instance, again + Timing.ElectionTimeoutMin);
        node.Role.Should().Be(RaftRole.Follower, "only C's vote at the new election counted");
    }
}
