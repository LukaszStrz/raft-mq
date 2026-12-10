using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Single-server membership changes and learners on one state machine (dissertation §4).
/// </summary>
public sealed class RaftStateMachineMembershipTests
{
    [Fact]
    public void Change_is_refused_until_the_leaders_first_entry_commits()
    {
        var (node, now) = Leader();

        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);

        node.LastMembershipOutcome.Should().Be(MembershipOutcome.ChangeInProgress);
        node.Configuration.Should().Be(ThreeVoters);
    }

    [Fact]
    public void Non_leader_refuses_a_change()
    {
        var node = Create(B);

        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), T0);

        node.LastMembershipOutcome.Should().Be(MembershipOutcome.NotLeader);
    }

    [Fact]
    public void Adding_a_node_appends_a_learner_entry_that_takes_effect_before_it_commits()
    {
        var (node, now) = CommittedLeader();

        var result = node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);

        node.LastMembershipOutcome.Should().Be(MembershipOutcome.Accepted);
        var entry = result.Log!.Entries.Should().ContainSingle().Subject;
        entry.Kind.Should().Be(LogEntryKind.Configuration);
        ConfigurationPayload.Decode(entry.Payload.Span).Should().Be(new ClusterConfiguration([A, B, C], [D], []));
        node.Configuration.IsLearner(D).Should().BeTrue();
        node.CommittedConfiguration.Should().Be(ThreeVoters);
        node.HasUncommittedConfiguration.Should().BeTrue();
        node.ProgressOf(D).Should().NotBeNull();
        result.Messages.Should().Contain(m => m.To == D && m.Body is AppendEntries);
    }

    [Fact]
    public void A_second_change_is_refused_until_the_first_commits()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);

        node.Step(new ChangeMembership(C, MembershipAction.Remove), now);
        node.LastMembershipOutcome.Should().Be(MembershipOutcome.ChangeInProgress);
        node.Step(new ChangeMembership(E, MembershipAction.AddVoter), now);
        node.LastMembershipOutcome.Should().Be(MembershipOutcome.ChangeInProgress);
        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [D], []));

        Commit(node, now);
        node.HasUncommittedConfiguration.Should().BeFalse();
        node.CommittedConfiguration.IsLearner(D).Should().BeTrue();

        node.Step(new ChangeMembership(C, MembershipAction.Remove), now);
        node.LastMembershipOutcome.Should().Be(MembershipOutcome.Accepted);
        node.Configuration.Should().Be(new ClusterConfiguration([A, B], [D], []));
    }

    [Fact]
    public void Learner_does_not_count_toward_commit()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);
        Commit(node, now);
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(1)), now);
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);

        node.Step(Ack(D, 1, node.Log.LastIndex), now);

        node.CommitIndex.Should().BeLessThan(node.Log.LastIndex, "a learner's copy does not count toward the majority");
        node.Step(Ack(C, 1, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(node.Log.LastIndex);
    }

    [Fact]
    public void Learner_that_keeps_up_is_promoted_after_one_election_timeout()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);
        Commit(node, now);
        var caughtUpAt = now;

        DateTimeOffset? promotedAt = null;
        for (var at = now; at < now + (3 * Timing.ElectionTimeoutMax) && promotedAt is null; at += Timing.HeartbeatInterval)
        {
            node.Step(Ack(D, 1, node.Log.LastIndex), at);
            node.Step(Ack(B, 1, node.Log.LastIndex), at);
            node.Step(Ack(C, 1, node.Log.LastIndex), at);
            node.Step(Tick.Instance, at);
            if (node.Configuration.IsVoter(D))
            {
                promotedAt = at;
            }
        }

        promotedAt.Should().NotBeNull();
        (promotedAt!.Value - caughtUpAt).Should().BeGreaterThanOrEqualTo(Timing.ElectionTimeoutMax);
        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C, D], [], []));
        node.Log[node.Log.LastIndex].Kind.Should().Be(LogEntryKind.Configuration);
        node.PendingPromotions.Should().BeEmpty();
    }

    [Fact]
    public void Learner_that_does_not_answer_is_not_promoted()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);
        Commit(node, now);

        for (var at = now; at < now + (3 * Timing.ElectionTimeoutMax); at += Timing.HeartbeatInterval)
        {
            node.Step(Ack(B, 1, node.Log.LastIndex), at);
            node.Step(Tick.Instance, at);
        }

        node.Configuration.IsLearner(D).Should().BeTrue();
        node.PendingPromotions.Should().Contain(D);
    }

    [Fact]
    public void Adding_an_existing_voter_or_removing_a_non_member_is_accepted_without_an_entry()
    {
        var (node, now) = CommittedLeader();

        node.Step(new ChangeMembership(B, MembershipAction.AddVoter), now).Log.Should().BeNull();
        node.LastMembershipOutcome.Should().Be(MembershipOutcome.Accepted);
        node.Step(new ChangeMembership(E, MembershipAction.Remove), now).Log.Should().BeNull();
        node.LastMembershipOutcome.Should().Be(MembershipOutcome.Accepted);
    }

    [Fact]
    public void Tombstoned_node_cannot_be_added()
    {
        var node = Create(A, new ClusterConfiguration([A], [], [E]));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);
        node.Step(new LogPersisted(1, 1), now);
        node.CommitIndex.Should().Be(1);

        node.Step(new ChangeMembership(E, MembershipAction.AddVoter), now);

        node.LastMembershipOutcome.Should().Be(MembershipOutcome.Tombstoned);
    }

    [Fact]
    public void The_only_voter_cannot_be_removed()
    {
        var node = Create(A, new ClusterConfiguration([A], [], []));
        var now = node.NextDeadline;
        node.Step(Tick.Instance, now);
        node.Step(new LogPersisted(1, 1), now);

        node.Step(new ChangeMembership(A, MembershipAction.Remove), now);

        node.LastMembershipOutcome.Should().Be(MembershipOutcome.LastVoter);
    }

    [Fact]
    public void Removing_a_voter_shrinks_the_majority_and_stops_replication_to_it()
    {
        var (node, now) = CommittedLeader();

        node.Step(new ChangeMembership(C, MembershipAction.Remove), now);

        node.Configuration.Should().Be(new ClusterConfiguration([A, B], [], []));
        node.ProgressOf(C).Should().BeNull();
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        node.Step(Ack(C, 1, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(1, "C no longer counts");
        node.Step(Ack(B, 1, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(node.Log.LastIndex);
    }

    [Fact]
    public void Leader_that_removes_itself_leads_without_counting_itself_and_steps_down_once_it_commits()
    {
        var (node, now) = CommittedLeader();

        node.Step(new ChangeMembership(A, MembershipAction.Remove), now);
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        node.Role.Should().Be(RaftRole.Leader);

        node.Step(Ack(B, 1, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(1, "the leader's own copy no longer counts, and B alone is not a majority of B and C");
        node.Role.Should().Be(RaftRole.Leader);

        var result = node.Step(Ack(C, 1, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(node.Log.LastIndex);
        node.Role.Should().Be(RaftRole.Follower);
        result.StatusChanged.Should().NotBeNull();

        // Not a voter: its election timer starts nothing.
        node.Step(Tick.Instance, node.NextDeadline).Messages.Should().BeEmpty();
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Former_leader_whose_removal_is_not_known_committed_can_still_be_elected_and_finish_it()
    {
        // A, leader of A and B, removed itself and stepped down before B got the entry. B cannot
        // win without A's vote, which A's longer log refuses, so A must campaign among B.
        var onlyB = new ClusterConfiguration([B], [], []);
        var node = Create(A, new ClusterConfiguration([A, B], [], []), State(1, lastLogIndex: 2, lastLogTerm: 1), log: [Entry(1, 1), ConfigurationEntry(2, 1, onlyB)]);
        node.Configuration.Should().Be(onlyB);
        node.Role.Should().Be(RaftRole.Follower);

        var now = node.NextDeadline;
        var preVote = node.Step(Tick.Instance, now);
        preVote.Messages.Should().ContainSingle(m => m.To == B && m.Body is RequestVote);
        node.Step(PreVoteGrant(B, 2), now);
        node.Role.Should().Be(RaftRole.Candidate);
        node.Step(Vote(B, 2, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader, "B alone is the majority of the configuration in effect");

        // It commits the removal with B's copy alone, then steps down for good.
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        node.Step(Ack(B, 2, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(node.Log.LastIndex);
        node.Role.Should().Be(RaftRole.Follower);
        node.Step(Tick.Instance, node.NextDeadline).Messages.Should().BeEmpty();
    }

    [Fact]
    public void Learner_does_not_start_elections_and_becomes_a_follower_when_promoted()
    {
        var node = Create(L, ThreeVotersOneLearner);
        node.Role.Should().Be(RaftRole.Learner);

        node.Step(Tick.Instance, node.NextDeadline).Messages.Should().BeEmpty();
        node.Role.Should().Be(RaftRole.Learner);

        var promoted = new ClusterConfiguration([A, B, C, L], [], []);
        node.Step(Append(A, 1, 0, 0, 0, ConfigurationEntry(1, 1, promoted)), node.NextDeadline);

        node.Configuration.Should().Be(promoted);
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Follower_takes_a_configuration_on_append_and_drops_it_when_the_entry_is_replaced()
    {
        var node = Create(B);
        var withD = new ClusterConfiguration([A, B, C], [D], []);
        node.Step(Append(A, 1, 0, 0, 0, ConfigurationEntry(1, 1, withD)), T0);
        node.Configuration.Should().Be(withD);
        node.CommittedConfiguration.Should().Be(ThreeVoters);

        // A leader of term 2 never had it: its entry replaces the uncommitted configuration.
        node.Step(Append(C, 2, 0, 0, 0, Entry(1, 2)), T0);

        node.Configuration.Should().Be(ThreeVoters);
    }

    [Fact]
    public void Malformed_configuration_entry_is_dropped_without_an_answer()
    {
        var node = Create(B);
        var bad = new LogEntry(1, 1, LogEntryKind.Configuration, T0, new byte[] { 1, 2, 3 });

        var result = node.Step(Append(A, 1, 0, 0, 0, bad), T0);

        result.Messages.Should().BeEmpty();
        node.Log.LastIndex.Should().Be(0);
        node.Configuration.Should().Be(ThreeVoters);
    }

    [Fact]
    public void Restarted_node_takes_its_configuration_from_its_log()
    {
        var withD = new ClusterConfiguration([A, B, C, D], [], []);
        var log = new[] { Entry(1, 1), ConfigurationEntry(2, 1, withD), Entry(3, 1) };

        var node = Create(D, ThreeVoters, log: log);

        node.Configuration.Should().Be(withD);
        node.ConfigurationAt(1).Should().Be(ThreeVoters);
        node.ConfigurationAt(2).Should().Be(withD);
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public void Compaction_keeps_the_configuration_and_a_snapshot_install_takes_the_snapshots()
    {
        var withD = new ClusterConfiguration([A, B, C], [D], []);
        var node = Create(B);
        node.Step(Append(A, 1, 0, 0, 2, Entry(1, 1), ConfigurationEntry(2, 1, withD)), T0);
        node.CommitIndex.Should().Be(2);

        node.Step(new CompactLog(new SnapshotMetadata(2, 1, withD)), T0);
        node.Log.BaseIndex.Should().Be(2);
        node.Configuration.Should().Be(withD);
        node.ConfigurationAt(2).Should().Be(withD);

        var later = new ClusterConfiguration([A, B, C, D], [], []);
        node.Step(new ReceivedMessage(A, 1, new InstallSnapshot(10, 1, later, 0, new byte[] { 1 }, Done: true)), T0);

        node.Log.BaseIndex.Should().Be(10);
        node.Configuration.Should().Be(later);
        node.CommittedConfiguration.Should().Be(later);
    }

    private static (RaftStateMachine Node, DateTimeOffset Now) CommittedLeader()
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
    private static void Commit(RaftStateMachine node, DateTimeOffset now)
    {
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        node.Step(Ack(B, node.CurrentTerm, node.Log.LastIndex), now);
        node.CommitIndex.Should().Be(node.Log.LastIndex);
    }

    private static LogEntry ConfigurationEntry(long index, long term, ClusterConfiguration configuration) =>
        new(index, term, LogEntryKind.Configuration, T0, ConfigurationPayload.Encode(configuration));
}
