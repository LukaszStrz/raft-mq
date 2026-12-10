using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Tombstones and <see cref="Removed"/>: a removed id never comes back, is told of its removal
/// once it commits, and cannot disrupt the cluster afterwards.
/// </summary>
public sealed class RaftStateMachineRemovalTests
{
    private static readonly ClusterConfiguration WithoutC = new([A, B], [], [C]);

    [Fact]
    public void Removal_tombstones_the_id()
    {
        var (node, now) = CommittedLeader();

        node.Step(new ChangeMembership(C, MembershipAction.Remove), now);

        node.Configuration.Should().Be(WithoutC);
        node.Step(new ChangeMembership(C, MembershipAction.AddVoter), now);
        node.LastMembershipOutcome.Should().Be(MembershipOutcome.Tombstoned);
    }

    [Fact]
    public void Removed_learner_is_tombstoned_too()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ChangeMembership(D, MembershipAction.AddVoter), now);
        Commit(node, now);

        node.Step(new ChangeMembership(D, MembershipAction.Remove), now);

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [], [D]));
    }

    [Fact]
    public void Leader_sends_Removed_only_once_the_removal_commits()
    {
        var (node, now) = CommittedLeader();

        var appended = node.Step(new ChangeMembership(C, MembershipAction.Remove), now);
        var persisted = node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        appended.Messages.Concat(persisted.Messages).Should().NotContain(m => m.Body is Removed);

        var committed = node.Step(Ack(B, 1, node.Log.LastIndex), now);

        node.CommitIndex.Should().Be(node.Log.LastIndex);
        committed.Messages.Should().ContainSingle(m => m.Body is Removed).Which.To.Should().Be(C);
        committed.Removed.Should().BeFalse();
        node.IsRemoved.Should().BeFalse();
    }

    [Fact]
    public void Tombstoned_node_is_answered_with_Removed_and_otherwise_ignored()
    {
        var node = Create(B, WithoutC);
        var term = node.CurrentTerm;

        foreach (var message in new[] { PreVoteFrom(C, 9, 100, 9), RequestVoteFrom(C, 9, 100, 9), Heartbeat(C, 9), HeartbeatAck(C, 9) })
        {
            var result = node.Step(message, T0);

            result.Messages.Should().ContainSingle().Which.Should().Be(new OutboundMessage(C, term, new Removed()));
            result.Persist.Should().BeNull();
            node.CurrentTerm.Should().Be(term, "a removed node must not raise the term");
            node.VotedFor.Should().BeNull();
            node.Leader.Should().BeNull();
        }
    }

    [Fact]
    public void Removal_that_is_not_committed_does_not_answer_with_Removed()
    {
        var node = Create(B);
        node.Step(Append(A, 1, 0, 0, 0, ConfigurationEntry(1, 1, WithoutC)), T0);
        node.Configuration.Should().Be(WithoutC);

        var result = node.Step(RequestVoteFrom(C, 2, 1, 1), T0 + Timing.ElectionTimeoutMax);

        result.Messages.Should().NotContain(m => m.Body is Removed);
        result.Messages.Should().ContainSingle(m => m.To == C && m.Body is RequestVoteResult);
    }

    [Fact]
    public void Node_that_gets_Removed_stops_for_good()
    {
        var node = Create(C);

        var result = node.Step(new ReceivedMessage(A, 1, new Removed()), T0);

        result.Removed.Should().BeTrue();
        result.Messages.Should().BeEmpty();
        node.IsRemoved.Should().BeTrue();
        node.NextDeadline.Should().Be(DateTimeOffset.MaxValue);
        node.Step(Tick.Instance, AfterMaxTimeout).Should().BeSameAs(StepResult.None);
        node.Step(RequestVoteFrom(A, 5), AfterMaxTimeout).Should().BeSameAs(StepResult.None);
        node.CurrentTerm.Should().Be(0);
    }

    [Fact]
    public void Follower_that_learns_its_own_removal_committed_is_removed()
    {
        var node = Create(C);
        node.Step(Append(A, 1, 0, 0, 0, Entry(1, 1), ConfigurationEntry(2, 1, WithoutC)), T0);
        node.IsRemoved.Should().BeFalse("the removal is not known to be committed");

        var result = node.Step(Append(A, 1, 2, 1, 2), T0);

        result.Removed.Should().BeTrue();
        result.Messages.Should().BeEmpty("a removed node answers nothing, not even this append");
        node.IsRemoved.Should().BeTrue();
    }

    [Fact]
    public void Truncated_removal_never_removes_the_node()
    {
        // C appends its own removal from A, the leader of term 1, which never commits it.
        var node = Create(C);
        node.Step(Append(A, 1, 0, 0, 1, Entry(1, 1), ConfigurationEntry(2, 1, WithoutC)), T0);
        node.Configuration.Should().Be(WithoutC);
        node.CommitIndex.Should().Be(1);

        // B, leader of term 2, never had it: its entry replaces the removal, and commits.
        var result = node.Step(Append(B, 2, 1, 1, 2, Entry(2, 2)), T0);

        node.Configuration.Should().Be(ThreeVoters);
        node.CommitIndex.Should().Be(2);
        result.Removed.Should().BeFalse();
        node.IsRemoved.Should().BeFalse();
        node.Step(Tick.Instance, node.NextDeadline).Messages.Should().NotBeEmpty("it campaigns as a voter again");
    }

    [Fact]
    public void Node_restarted_with_its_committed_removal_in_its_snapshot_is_removed()
    {
        var state = new RaftStorageState(1, null, 3, 2, 1, new SnapshotMetadata(2, 1, WithoutC), null, null);

        var node = new RaftStateMachine(C, ThreeVoters, Timing, RaftReplicationOptions.Default, new Random(1), state, [], T0);

        node.IsRemoved.Should().BeTrue();
        node.NextDeadline.Should().Be(DateTimeOffset.MaxValue);
    }

    [Fact]
    public void Removed_node_coming_back_cannot_disrupt_an_election()
    {
        // B and A form the cluster after C's removal committed; C missed it and comes back with a
        // high term and a log as long as theirs.
        var node = Create(B, ThreeVoters, log: [Entry(1, 1), ConfigurationEntry(2, 1, WithoutC)]);
        node.Step(Append(A, 1, 2, 1, 2), T0);
        node.CommittedConfiguration.Should().Be(WithoutC);

        // A crashes; B's election timer fires and it campaigns. C's requests change nothing.
        var at = node.NextDeadline;
        node.Step(PreVoteFrom(C, 50, 2, 1), at).Messages.Should().ContainSingle(m => m.Body is Removed);
        node.Step(RequestVoteFrom(C, 50, 2, 1), at).Messages.Should().ContainSingle(m => m.Body is Removed);
        node.CurrentTerm.Should().Be(1);

        Campaign(node, at);
        node.Step(Vote(A, 2, granted: true), at);
        node.Role.Should().Be(RaftRole.Leader);
        node.CurrentTerm.Should().Be(2);
    }
}
