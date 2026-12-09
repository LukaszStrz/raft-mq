using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Leader election rules of the Raft paper, §5.1, §5.2 and §5.4.1, on the pure state machine.
/// </summary>
public sealed class RaftStateMachineElectionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly RaftTimingOptions Timing = RaftTimingOptions.Default;

    private static readonly NodeId A = NodeId.Parse("00000000000000000000000000000001");
    private static readonly NodeId B = NodeId.Parse("00000000000000000000000000000002");
    private static readonly NodeId C = NodeId.Parse("00000000000000000000000000000003");
    private static readonly NodeId D = NodeId.Parse("00000000000000000000000000000004");
    private static readonly NodeId E = NodeId.Parse("00000000000000000000000000000005");
    private static readonly NodeId L = NodeId.Parse("0000000000000000000000000000000f");

    private static readonly ClusterConfiguration ThreeVoters = new([A, B, C], [], []);
    private static readonly ClusterConfiguration ThreeVotersOneLearner = new([A, B, C], [L], []);

    private static readonly DateTimeOffset AfterMaxTimeout = T0 + Timing.ElectionTimeoutMax;

    // Follower: starting an election (§5.2)

    [Fact]
    public void Follower_starts_as_follower_with_no_leader()
    {
        var node = Create(A);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 0, null));
        node.NextDeadline.Should().BeOnOrAfter(T0 + Timing.ElectionTimeoutMin).And.BeOnOrBefore(AfterMaxTimeout);
    }

    [Fact]
    public void Follower_does_nothing_before_its_election_timeout()
    {
        var node = Create(A);

        var result = node.Step(Tick.Instance, node.NextDeadline - TimeSpan.FromTicks(1));

        result.IsEmpty.Should().BeTrue();
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Follower_becomes_candidate_after_its_election_timeout()
    {
        var node = Create(A, state: State(term: 4, lastLogIndex: 7, lastLogTerm: 3));

        var result = node.Step(Tick.Instance, node.NextDeadline);

        node.Status.Should().Be(new RaftStatus(RaftRole.Candidate, 5, null));
        node.VotedFor.Should().Be(A);
        result.Persist.Should().Be(new TermAndVote(5, A));
        result.StatusChanged.Should().Be(node.Status);
        result.Messages.Should().BeEquivalentTo(
        [
            new OutboundMessage(B, 5, new RequestVote(7, 3, PreVote: false, LeadershipTransfer: false)),
            new OutboundMessage(C, 5, new RequestVote(7, 3, PreVote: false, LeadershipTransfer: false)),
        ]);
    }

    [Fact]
    public void Candidate_does_not_ask_learners_for_votes()
    {
        var node = Create(A, ThreeVotersOneLearner);

        var result = node.Step(Tick.Instance, node.NextDeadline);

        result.Messages.Select(m => m.To).Should().BeEquivalentTo([B, C]);
    }

    [Fact]
    public void Election_timeouts_are_randomized_within_the_configured_range()
    {
        var random = new Random(1234);
        var deadlines = Enumerable.Range(0, 200)
            .Select(_ => Create(A, random: random).NextDeadline)
            .ToList();

        deadlines.Should().AllSatisfy(d => d.Should().BeOnOrAfter(T0 + Timing.ElectionTimeoutMin).And.BeOnOrBefore(AfterMaxTimeout));
        deadlines.Distinct().Should().HaveCountGreaterThan(100, "each timeout is drawn at random");
    }

    [Fact]
    public void Learner_never_starts_an_election()
    {
        var node = Create(L, ThreeVotersOneLearner);
        node.Role.Should().Be(RaftRole.Learner);

        var result = node.Step(Tick.Instance, node.NextDeadline);

        result.IsEmpty.Should().BeTrue();
        node.Status.Should().Be(new RaftStatus(RaftRole.Learner, 0, null));
        node.NextDeadline.Should().BeAfter(AfterMaxTimeout - TimeSpan.FromTicks(1));
    }

    [Fact]
    public void Node_outside_the_configuration_never_starts_an_election()
    {
        var node = Create(D);

        var result = node.Step(Tick.Instance, node.NextDeadline);

        result.IsEmpty.Should().BeTrue();
        node.Role.Should().Be(RaftRole.Follower);
    }

    // Candidate: winning, losing, splitting (§5.2)

    [Fact]
    public void Candidate_with_votes_from_a_majority_becomes_leader_and_sends_heartbeats_to_all_members()
    {
        var node = Create(A, ThreeVotersOneLearner, State(term: 1, lastLogIndex: 3, lastLogTerm: 1));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(Vote(B, 2, granted: true), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Leader, 2, A));
        result.StatusChanged.Should().Be(node.Status);
        result.Persist.Should().BeNull("the vote for itself was persisted when the election started");
        result.Messages.Should().BeEquivalentTo(
        [
            new OutboundMessage(B, 2, new AppendEntries(3, 1, [], 0)),
            new OutboundMessage(C, 2, new AppendEntries(3, 1, [], 0)),
            new OutboundMessage(L, 2, new AppendEntries(3, 1, [], 0)),
        ]);
        node.NextDeadline.Should().Be(now + Timing.HeartbeatInterval);
    }

    [Fact]
    public void Candidate_without_a_majority_stays_candidate()
    {
        var node = Create(A, Five());
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        node.Step(Vote(B, 1, granted: true), now);
        node.Step(Vote(C, 1, granted: false), now);
        node.Step(Vote(D, 1, granted: false), now);

        node.Role.Should().Be(RaftRole.Candidate);
    }

    [Fact]
    public void Duplicate_votes_from_one_voter_count_once()
    {
        var node = Create(A, Five());
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        node.Step(Vote(B, 1, granted: true), now);
        node.Step(Vote(B, 1, granted: true), now);
        node.Step(Vote(B, 1, granted: true), now);

        node.Role.Should().Be(RaftRole.Candidate);

        node.Step(Vote(C, 1, granted: true), now);

        node.Role.Should().Be(RaftRole.Leader);
    }

    [Fact]
    public void Votes_from_nodes_that_are_not_voters_do_not_count()
    {
        var node = Create(A, ThreeVotersOneLearner);
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        node.Step(Vote(L, 1, granted: true), now);
        node.Step(Vote(D, 1, granted: true), now);

        node.Role.Should().Be(RaftRole.Candidate);
    }

    [Fact]
    public void Votes_from_an_earlier_term_do_not_count()
    {
        var node = Create(A);
        node.Step(Tick.Instance, node.NextDeadline);
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);
        node.CurrentTerm.Should().Be(2);

        var result = node.Step(Vote(B, 1, granted: true), now);

        result.IsEmpty.Should().BeTrue();
        node.Role.Should().Be(RaftRole.Candidate);
    }

    [Fact]
    public void Candidate_that_hears_from_a_leader_of_its_term_becomes_follower()
    {
        var node = Create(A);
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(Heartbeat(B, 1), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 1, B));
        node.VotedFor.Should().Be(A, "stepping down in the same term keeps the vote");
        result.StatusChanged.Should().Be(node.Status);
        result.Persist.Should().BeNull();
    }

    [Fact]
    public void Candidate_that_hears_from_a_leader_of_a_higher_term_becomes_its_follower()
    {
        var node = Create(A);
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);

        var result = node.Step(Heartbeat(B, 3), now);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 3, B));
        node.VotedFor.Should().BeNull();
        result.Persist.Should().Be(new TermAndVote(3, null));
    }

    [Fact]
    public void Candidate_starts_a_new_election_when_the_vote_splits()
    {
        var node = Create(A);
        node.Step(Tick.Instance, node.NextDeadline);
        node.Step(Vote(B, 1, granted: false), node.NextDeadline - TimeSpan.FromTicks(1));

        var result = node.Step(Tick.Instance, node.NextDeadline);

        node.Status.Should().Be(new RaftStatus(RaftRole.Candidate, 2, null));
        result.Persist.Should().Be(new TermAndVote(2, A));
        result.Messages.Should().HaveCount(2).And.AllSatisfy(m => m.Term.Should().Be(2));
    }

    [Fact]
    public void Single_voter_becomes_leader_on_its_first_election_timeout()
    {
        var node = Create(A, new ClusterConfiguration([A], [L], []));

        var result = node.Step(Tick.Instance, node.NextDeadline);

        node.Status.Should().Be(new RaftStatus(RaftRole.Leader, 1, A));
        result.Persist.Should().Be(new TermAndVote(1, A));
        result.Messages.Should().ContainSingle().Which.To.Should().Be(L);
    }

    // Leader (§5.2)

    [Fact]
    public void Leader_sends_empty_heartbeats_every_heartbeat_interval()
    {
        var (node, now) = Leader();

        node.Step(Tick.Instance, now + Timing.HeartbeatInterval - TimeSpan.FromTicks(1)).IsEmpty.Should().BeTrue();

        var due = now + Timing.HeartbeatInterval;
        var result = node.Step(Tick.Instance, due);

        result.Messages.Should().HaveCount(2).And.AllSatisfy(m =>
        {
            m.Term.Should().Be(1);
            m.Body.Should().BeOfType<AppendEntries>().Which.Entries.Should().BeEmpty();
        });
        node.NextDeadline.Should().Be(due + Timing.HeartbeatInterval);
    }

    [Fact]
    public void Leader_never_starts_an_election_while_it_leads()
    {
        var (node, now) = Leader();

        for (var t = now; t < now + (Timing.ElectionTimeoutMax * 3); t += Timing.HeartbeatInterval)
        {
            node.Step(Tick.Instance, t);
        }

        node.Status.Should().Be(new RaftStatus(RaftRole.Leader, 1, A));
    }

    [Fact]
    public void Leader_ignores_an_AppendEntries_of_its_own_term()
    {
        var (node, now) = Leader();

        var result = node.Step(Heartbeat(B, 1), now);

        result.IsEmpty.Should().BeTrue();
        node.Status.Should().Be(new RaftStatus(RaftRole.Leader, 1, A));
    }

    // Follower: timer resets (§5.2)

    [Fact]
    public void Heartbeat_from_the_leader_resets_the_election_timer()
    {
        var node = Create(A);
        var deadline = node.NextDeadline;

        var result = node.Step(Heartbeat(B, 1), deadline - TimeSpan.FromMilliseconds(1));
        result.StatusChanged.Should().Be(new RaftStatus(RaftRole.Follower, 1, B));
        result.Persist.Should().Be(new TermAndVote(1, null));

        node.Step(Tick.Instance, deadline).IsEmpty.Should().BeTrue();
        node.NextDeadline.Should().BeOnOrAfter(deadline - TimeSpan.FromMilliseconds(1) + Timing.ElectionTimeoutMin);
    }

    [Fact]
    public void Repeated_heartbeats_keep_a_follower_from_starting_an_election()
    {
        var node = Create(A);
        var now = T0;

        for (var i = 0; i < 100; i++)
        {
            now += Timing.HeartbeatInterval;
            node.Step(Heartbeat(B, 1), now);
            node.Step(Tick.Instance, now);
        }

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 1, B));
    }

    [Fact]
    public void Granting_a_vote_resets_the_election_timer()
    {
        var node = Create(A);
        var deadline = node.NextDeadline;

        node.Step(RequestVoteFrom(B, 1), deadline - TimeSpan.FromMilliseconds(1));

        node.NextDeadline.Should().BeOnOrAfter(deadline - TimeSpan.FromMilliseconds(1) + Timing.ElectionTimeoutMin);
    }

    [Fact]
    public void Rejecting_a_vote_does_not_reset_the_election_timer()
    {
        var node = Create(A, state: State(term: 1, lastLogIndex: 5, lastLogTerm: 1));
        var deadline = node.NextDeadline;

        node.Step(RequestVoteFrom(B, 2, lastLogIndex: 1, lastLogTerm: 1), deadline - TimeSpan.FromMilliseconds(1));

        node.NextDeadline.Should().Be(deadline);
    }

    [Fact]
    public void Learner_follows_the_leader_and_stays_learner()
    {
        var node = Create(L, ThreeVotersOneLearner);

        var result = node.Step(Heartbeat(A, 1), T0);

        node.Status.Should().Be(new RaftStatus(RaftRole.Learner, 1, A));
        result.StatusChanged.Should().Be(node.Status);
    }

    // Terms (§5.1)

    [Theory]
    [MemberData(nameof(HigherTermBodies))]
    public void Leader_steps_down_on_any_message_with_a_higher_term(MessageBody body)
    {
        var (node, now) = Leader();

        var result = node.Step(new ReceivedMessage(B, 5, body), now);

        node.Role.Should().Be(RaftRole.Follower);
        node.CurrentTerm.Should().Be(5);
        result.StatusChanged!.Value.Role.Should().Be(RaftRole.Follower);
        result.Persist!.Value.Term.Should().Be(5);
        node.NextDeadline.Should().BeOnOrAfter(now + Timing.ElectionTimeoutMin);
    }

    public static TheoryData<MessageBody> HigherTermBodies() =>
    [
        new AppendEntriesResult(false, 0, 0, 0),
        new RequestVoteResult(false, false),
        new RequestVote(0, 0, false, false),
        new AppendEntries(0, 0, [], 0),
    ];

    [Fact]
    public void Stale_leader_is_rejected_with_the_current_term()
    {
        var node = Create(A, state: State(term: 3));

        var result = node.Step(Heartbeat(B, 2), T0);

        result.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(B, 3, new AppendEntriesResult(false, 0, 0, 0)));
        result.IsEmpty.Should().BeFalse();
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, 3, null));
    }

    [Fact]
    public void Stale_vote_request_is_rejected_with_the_current_term()
    {
        var node = Create(A, state: State(term: 3));

        var result = node.Step(RequestVoteFrom(B, 2), T0);

        result.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(B, 3, new RequestVoteResult(false, false)));
        result.Persist.Should().BeNull();
        node.VotedFor.Should().BeNull();
    }

    [Fact]
    public void Higher_term_clears_the_vote_and_persists_before_the_reply()
    {
        var node = Create(A, state: State(term: 1, votedFor: C));

        var result = node.Step(RequestVoteFrom(B, 2), T0);

        node.VotedFor.Should().Be(B);
        result.Persist.Should().Be(new TermAndVote(2, B));
        result.Messages.Should().ContainSingle().Which.Should().Be(
            new OutboundMessage(B, 2, new RequestVoteResult(true, false)));
    }

    [Fact]
    public void Message_from_itself_is_ignored()
    {
        var node = Create(A);

        node.Step(RequestVoteFrom(A, 9), T0).IsEmpty.Should().BeTrue();
        node.CurrentTerm.Should().Be(0);
    }

    [Fact]
    public void PreVote_messages_never_change_the_term_or_vote()
    {
        var node = Create(A, state: State(term: 1));

        var r1 = node.Step(new ReceivedMessage(B, 2, new RequestVote(0, 0, PreVote: true, LeadershipTransfer: false)), T0);
        var r2 = node.Step(new ReceivedMessage(B, 2, new RequestVoteResult(true, PreVote: true)), T0);

        r1.IsEmpty.Should().BeTrue();
        r2.IsEmpty.Should().BeTrue();
        node.CurrentTerm.Should().Be(1);
        node.VotedFor.Should().BeNull();
    }

    // Term overflow: the serializer accepts any non-negative long term.

    [Fact]
    public void Node_follows_a_leader_at_the_maximum_term()
    {
        var node = Create(A);

        node.Step(Heartbeat(B, long.MaxValue), T0);

        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, long.MaxValue, B));
    }

    [Fact]
    public void Node_at_the_maximum_term_does_not_start_an_election_or_overflow()
    {
        var node = Create(A, state: State(term: long.MaxValue));
        var deadline = node.NextDeadline;

        var result = node.Step(Tick.Instance, deadline);

        result.IsEmpty.Should().BeTrue();
        node.Status.Should().Be(new RaftStatus(RaftRole.Follower, long.MaxValue, null));
        node.NextDeadline.Should().BeAfter(deadline, "the timer is re-armed so the loop does not spin");
    }

    [Fact]
    public void Node_at_the_maximum_term_still_votes()
    {
        var node = Create(A, state: State(term: long.MaxValue));

        var result = node.Step(RequestVoteFrom(B, long.MaxValue), T0);

        result.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(true, false));
    }

    // Election restriction (§5.4.1)

    [Theory]
    [InlineData(10, 3, 10, 3, true)] // same last term and length
    [InlineData(11, 3, 10, 3, true)] // same last term, longer log
    [InlineData(9, 3, 10, 3, false)] // same last term, shorter log
    [InlineData(1, 4, 10, 3, true)] // higher last term wins even with a shorter log
    [InlineData(50, 2, 10, 3, false)] // lower last term loses even with a longer log
    [InlineData(0, 0, 0, 0, true)] // both empty
    [InlineData(0, 0, 1, 1, false)] // empty candidate log against a non-empty one
    [InlineData(-1, -1, 0, 0, false)] // nonsense from the wire is never more up to date
    public void Vote_is_granted_only_to_a_candidate_whose_log_is_at_least_as_up_to_date(
        long candidateIndex, long candidateTerm, long ownIndex, long ownTerm, bool granted)
    {
        var node = Create(A, state: State(term: 5, lastLogIndex: ownIndex, lastLogTerm: ownTerm));

        var result = node.Step(RequestVoteFrom(B, 6, candidateIndex, candidateTerm), T0);

        result.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(granted, false));
        node.VotedFor.Should().Be(granted ? B : null);
        node.CurrentTerm.Should().Be(6, "the higher term is adopted even when the vote is rejected");
    }

    // One vote per term

    [Fact]
    public void Vote_is_never_granted_to_two_candidates_in_one_term()
    {
        var node = Create(A);

        var first = node.Step(RequestVoteFrom(B, 1), T0);
        var second = node.Step(RequestVoteFrom(C, 1), T0);

        first.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(true, false));
        second.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(false, false));
        second.Persist.Should().BeNull();
        node.VotedFor.Should().Be(B);
    }

    [Fact]
    public void Repeated_request_from_the_same_candidate_gets_the_same_vote_without_a_new_write()
    {
        var node = Create(A);
        node.Step(RequestVoteFrom(B, 1), T0);

        var again = node.Step(RequestVoteFrom(B, 1), T0);

        again.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(true, false));
        again.Persist.Should().BeNull();
    }

    [Fact]
    public void Candidate_does_not_vote_for_another_candidate_in_its_term()
    {
        var node = Create(A);
        node.Step(Tick.Instance, node.NextDeadline);

        var result = node.Step(RequestVoteFrom(B, 1), T0);

        result.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(false, false));
        node.VotedFor.Should().Be(A);
    }

    [Fact]
    public void Vote_loaded_from_storage_is_kept_after_a_restart()
    {
        var node = Create(A, state: State(term: 4, votedFor: B));

        var result = node.Step(RequestVoteFrom(C, 4), T0);

        result.Messages.Should().ContainSingle().Which.Body.Should().Be(new RequestVoteResult(false, false));
        node.VotedFor.Should().Be(B);
    }

    [Fact]
    public void Random_message_storm_never_grants_two_votes_in_one_term()
    {
        var random = new Random(42);
        NodeId[] peers = [B, C, D, E];
        var node = Create(A, Five(), random: new Random(7));
        var grants = new Dictionary<long, HashSet<NodeId>>();
        var now = T0;

        for (var i = 0; i < 5000; i++)
        {
            now += TimeSpan.FromMilliseconds(random.Next(0, 400));
            var from = peers[random.Next(peers.Length)];
            var term = Math.Max(0, node.CurrentTerm + random.Next(-1, 3));
            RaftInput input = random.Next(5) switch
            {
                0 => Tick.Instance,
                1 => Heartbeat(from, term),
                2 => Vote(from, term, random.Next(2) == 0),
                _ => RequestVoteFrom(from, term, random.Next(0, 3), random.Next(0, 3)),
            };

            var result = node.Step(input, now);

            foreach (var message in result.Messages)
            {
                if (message.Body is RequestVoteResult { VoteGranted: true })
                {
                    var voters = grants.TryGetValue(message.Term, out var set) ? set : grants[message.Term] = [];
                    voters.Add(message.To);
                    voters.Should().HaveCount(1, $"term {message.Term} must have one vote at most");
                }
            }

            if (node.VotedFor is { } votedFor && grants.TryGetValue(node.CurrentTerm, out var granted))
            {
                granted.Should().OnlyContain(n => n == votedFor);
            }
        }

        grants.Should().NotBeEmpty("the storm must exercise vote granting");
    }

    // Construction

    [Fact]
    public void Invalid_timing_is_rejected()
    {
        var timing = Timing with { HeartbeatInterval = Timing.ElectionTimeoutMin };

        var act = () => Create(A, timing: timing);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Inverted_election_range_is_rejected()
    {
        var timing = Timing with { ElectionTimeoutMax = Timing.ElectionTimeoutMin - TimeSpan.FromTicks(1) };

        var act = () => Create(A, timing: timing);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Fixed_election_timeout_is_allowed()
    {
        var timing = Timing with { ElectionTimeoutMax = Timing.ElectionTimeoutMin };

        Create(A, timing: timing).NextDeadline.Should().Be(T0 + Timing.ElectionTimeoutMin);
    }

    [Fact]
    public void Received_message_rejects_a_negative_term()
    {
        var act = () => new ReceivedMessage(B, -1, new RequestVoteResult(true, false));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Received_message_is_built_from_an_envelope()
    {
        var body = new RequestVoteResult(true, false);
        var envelope = new Envelope(ProtocolVersion.Current, "c", B, A, 7, "inc", body);

        ReceivedMessage.FromEnvelope(envelope).Should().Be(new ReceivedMessage(B, 7, body));
    }

    // Helpers

    private static ClusterConfiguration Five() => new([A, B, C, D, E], [], []);

    private static RaftStorageState State(long term = 0, NodeId? votedFor = null, long lastLogIndex = 0, long lastLogTerm = 0) =>
        new(term, votedFor, 1, lastLogIndex, lastLogTerm, null, null, null);

    private static RaftStateMachine Create(
        NodeId self,
        ClusterConfiguration? configuration = null,
        RaftStorageState? state = null,
        Random? random = null,
        RaftTimingOptions? timing = null) =>
        new(self, configuration ?? ThreeVoters, timing ?? Timing, random ?? new Random(1), state ?? State(), T0);

    private static (RaftStateMachine Node, DateTimeOffset Now) Leader()
    {
        var node = Create(A);
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);
        node.Step(Vote(B, 1, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);
        return (node, now);
    }

    private static ReceivedMessage Vote(NodeId from, long term, bool granted) =>
        new(from, term, new RequestVoteResult(granted, PreVote: false));

    private static ReceivedMessage Heartbeat(NodeId from, long term) =>
        new(from, term, new AppendEntries(0, 0, [], 0));

    private static ReceivedMessage RequestVoteFrom(NodeId from, long term, long lastLogIndex = 0, long lastLogTerm = 0) =>
        new(from, term, new RequestVote(lastLogIndex, lastLogTerm, PreVote: false, LeadershipTransfer: false));
}
