using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// PreVote (dissertation §9.6): a node asks whether it would win before it raises its term, and a
/// PreVote never changes the receiver's term or vote.
/// </summary>
public sealed class RaftStateMachinePreVoteTests
{
    // Pre-candidate

    [Fact]
    public void Election_timeout_starts_a_PreVote_without_changing_the_term_or_vote()
    {
        var node = Create(A, state: State(term: 4, votedFor: B, lastLogIndex: 7, lastLogTerm: 3));

        var result = node.Step(Tick.Instance, node.NextDeadline);

        node.Status.Should().Be(new RaftStatus(RaftRole.PreCandidate, 4, null));
        node.VotedFor.Should().Be(B);
        result.Persist.Should().BeNull("a PreVote writes nothing");
        result.StatusChanged.Should().Be(node.Status);
        result.Messages.Should().BeEquivalentTo(
        [
            new OutboundMessage(B, 5, new RequestVote(7, 3, PreVote: true, LeadershipTransfer: false)),
            new OutboundMessage(C, 5, new RequestVote(7, 3, PreVote: true, LeadershipTransfer: false)),
        ]);
    }

    [Fact]
    public void Pre_candidate_without_a_majority_of_grants_stays_pre_candidate()
    {
        var node = Create(A, Five());
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(PreVoteGrant(B, 1), now);

        result.IsEmpty.Should().BeTrue();
        node.Status.Should().Be(new RaftStatus(RaftRole.PreCandidate, 0, null));
    }

    [Fact]
    public void Duplicate_grants_and_grants_from_non_voters_do_not_count()
    {
        var node = Create(A, new ClusterConfiguration([A, B, C, D, E], [L], []));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        node.Step(PreVoteGrant(B, 1), now);
        node.Step(PreVoteGrant(B, 1), now);
        node.Step(PreVoteGrant(L, 1), now);
        node.Step(PreVoteGrant(NodeId.Parse("000000000000000000000000000000aa"), 1), now);

        node.Role.Should().Be(RaftRole.PreCandidate);

        node.Step(PreVoteGrant(C, 1), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Candidate, 1, null));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public void Grant_for_another_term_does_not_count(long term)
    {
        var node = Create(A, state: State(term: 4));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(PreVoteGrant(B, term), now);

        result.IsEmpty.Should().BeTrue();
        node.Status.Should().Be(new RaftStatus(RaftRole.PreCandidate, 4, null));
    }

    [Fact]
    public void Majority_of_grants_starts_a_real_election_in_the_next_term()
    {
        var node = Create(A, state: State(term: 4, lastLogIndex: 7, lastLogTerm: 3));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(PreVoteGrant(C, 5), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Candidate, 5, null));
        node.VotedFor.Should().Be(A);
        result.Persist.Should().Be(new TermAndVote(5, A));
        result.Messages.Should().BeEquivalentTo(
        [
            new OutboundMessage(B, 5, new RequestVote(7, 3, PreVote: false, LeadershipTransfer: false)),
            new OutboundMessage(C, 5, new RequestVote(7, 3, PreVote: false, LeadershipTransfer: false)),
        ]);
    }

    [Fact]
    public void Refusal_with_a_higher_term_moves_the_pre_candidate_to_that_term()
    {
        var node = Create(A, state: State(term: 4));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(PreVoteReject(B, 7), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 7, null));
        result.Persist.Should().Be(new TermAndVote(7, null));
    }

    [Fact]
    public void Refusal_with_the_current_term_changes_nothing()
    {
        var node = Create(A, state: State(term: 4));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(PreVoteReject(B, 4), now);

        result.IsEmpty.Should().BeTrue();
        node.Role.Should().Be(RaftRole.PreCandidate);
    }

    [Fact]
    public void Each_timeout_starts_a_new_round_and_forgets_earlier_grants()
    {
        var node = Create(A, Five());
        node.Step(Tick.Instance, node.NextDeadline);
        node.Step(PreVoteGrant(B, 1), node.NextDeadline - TimeSpan.FromTicks(1));

        var timeout = node.NextDeadline;
        var result = node.Step(Tick.Instance, timeout);

        result.Messages.Should().HaveCount(4).And.AllSatisfy(m => m.Term.Should().Be(1));
        node.Step(PreVoteGrant(C, 1), timeout);
        node.Role.Should().Be(RaftRole.PreCandidate, "B's grant belonged to the previous round");

        node.Step(PreVoteGrant(D, 1), timeout);
        node.Role.Should().Be(RaftRole.Candidate);
    }

    [Fact]
    public void Pre_candidate_that_hears_from_a_leader_of_its_term_follows_it()
    {
        var node = Create(A, state: State(term: 2));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(Heartbeat(B, 2), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 2, B));
        result.Persist.Should().BeNull();

        node.Step(PreVoteGrant(C, 3), now).IsEmpty.Should().BeTrue("the PreVote round is over");
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Pre_candidate_that_grants_a_real_vote_becomes_follower()
    {
        var node = Create(A, state: State(term: 2));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(RequestVoteFrom(B, 2), now);

        result.Messages.Should().ContainSingle().Which.Should().Be(new OutboundMessage(B, 2, new RequestVoteResult(true, false)));
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 2, null));
        result.StatusChanged.Should().Be(node.Status);
        node.VotedFor.Should().Be(B);
        node.Step(PreVoteGrant(C, 3), now).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void Candidate_ignores_PreVote_grants()
    {
        var node = Create(A, Five());
        var now = node.NextDeadline;
        Campaign(node, now);

        var result = node.Step(PreVoteGrant(D, 2), now);

        result.IsEmpty.Should().BeTrue();
        node.Status.Should().Be(new RaftStatus(RaftRole.Candidate, 1, null));
    }

    [Fact]
    public void Node_at_the_maximum_term_ignores_PreVote_grants()
    {
        var node = Create(A, state: State(term: long.MaxValue));

        var result = node.Step(PreVoteGrant(B, long.MaxValue), T0);

        result.IsEmpty.Should().BeTrue();
        node.Role.Should().Be(RaftRole.Follower);
    }

    // Voter answering a PreVote

    [Fact]
    public void PreVote_is_granted_without_changing_the_term_vote_or_timer()
    {
        var node = Create(A, state: State(term: 1, votedFor: C));
        var deadline = node.NextDeadline;

        var result = node.Step(PreVoteFrom(B, 2), T0);

        result.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(B, 2, new RequestVoteResult(true, PreVote: true)));
        result.Persist.Should().BeNull();
        result.StatusChanged.Should().BeNull();
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 1, null));
        node.VotedFor.Should().Be(C, "a PreVote is for the next term, so the vote in this term does not matter");
        node.NextDeadline.Should().Be(deadline);
    }

    [Fact]
    public void PreVote_for_a_term_not_above_the_current_one_is_refused_with_the_current_term()
    {
        var node = Create(A, state: State(term: 3));

        var result = node.Step(PreVoteFrom(B, 3), T0);

        result.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(B, 3, new RequestVoteResult(false, PreVote: true)));
        node.CurrentTerm.Should().Be(3);
    }

    [Theory]
    [InlineData(9, 3, false)] // same last term, shorter log
    [InlineData(50, 2, false)] // lower last term
    [InlineData(10, 3, true)]
    [InlineData(1, 4, true)]
    public void PreVote_follows_the_election_restriction(long candidateIndex, long candidateTerm, bool granted)
    {
        var node = Create(A, state: State(term: 5, lastLogIndex: 10, lastLogTerm: 3));

        var result = node.Step(PreVoteFrom(B, 6, candidateIndex, candidateTerm), T0);

        result.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(granted, PreVote: true));
        node.CurrentTerm.Should().Be(5);
    }

    [Fact]
    public void Follower_that_hears_from_its_leader_refuses_PreVotes_until_the_shortest_timeout_passes()
    {
        var node = Create(A);
        node.Step(Heartbeat(B, 1), T0);

        var during = node.Step(PreVoteFrom(C, 2), T0 + Timing.ElectionTimeoutMin - TimeSpan.FromTicks(1));
        var after = node.Step(PreVoteFrom(C, 2), T0 + Timing.ElectionTimeoutMin);

        during.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(C, 1, new RequestVoteResult(false, PreVote: true)));
        after.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(C, 2, new RequestVoteResult(true, PreVote: true)));
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 1, B));
    }

    [Fact]
    public void Leader_refuses_PreVotes()
    {
        var (node, now) = Leader();

        var result = node.Step(PreVoteFrom(C, 2), now);

        result.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(C, 1, new RequestVoteResult(false, PreVote: true)));
        node.Status.Should().Be(new RaftStatus(RaftRole.Leader, 1, A));
    }

    [Fact]
    public void PreVote_with_a_huge_term_does_not_move_the_receiver_to_it()
    {
        var node = Create(A, state: State(term: 1));

        var result = node.Step(PreVoteFrom(B, long.MaxValue), T0);

        result.Persist.Should().BeNull();
        node.CurrentTerm.Should().Be(1);
    }
}
