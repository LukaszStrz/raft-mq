using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Automatic membership on one state machine: the leader adds the nodes it hears on the control
/// channel as learners and promotes them once caught up (<see cref="NodeHeard"/>).
/// </summary>
public sealed class RaftStateMachineAutoMembershipTests
{
    private static readonly RaftReplicationOptions Manual = RaftReplicationOptions.Default with { AutoMembership = false };

    [Fact]
    public void Leader_adds_a_node_it_hears_as_a_learner()
    {
        var (node, now) = CommittedLeader();

        var result = node.Step(new NodeHeard(D), now);

        var entry = result.Log!.Entries.Should().ContainSingle().Subject;
        ConfigurationPayload.Decode(entry.Payload.Span).Should().Be(new ClusterConfiguration([A, B, C], [D], []));
        node.PendingPromotions.Should().Contain(D);
        result.Messages.Should().Contain(m => m.To == D && m.Body is AppendEntries);
    }

    [Fact]
    public void Heard_node_becomes_a_voter_once_it_has_caught_up()
    {
        var (node, now) = CommittedLeader();
        node.Step(new NodeHeard(D), now);
        Commit(node, now);

        for (var at = now; at < now + (3 * Timing.ElectionTimeoutMax) && !node.Configuration.IsVoter(D); at += Timing.HeartbeatInterval)
        {
            node.Step(Ack(D, 1, node.Log.LastIndex), at);
            node.Step(Ack(B, 1, node.Log.LastIndex), at);
            node.Step(Tick.Instance, at);
        }

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C, D], [], []));
    }

    [Fact]
    public void Node_heard_while_a_change_is_in_progress_is_added_on_a_later_heartbeat()
    {
        var (node, now) = Leader();

        node.Step(new NodeHeard(D), now).Log.Should().BeNull("the leader's first entry is not committed yet");
        Commit(node, now);
        node.Step(new NodeHeard(D), now);
        node.Step(new NodeHeard(E), now).Log.Should().BeNull("the entry adding D is not committed yet");
        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [D], []));

        Commit(node, now);
        node.Step(new NodeHeard(E), now);

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [D, E], []));
    }

    [Fact]
    public void Hearing_a_member_again_appends_nothing()
    {
        var (node, now) = CommittedLeader();
        node.Step(new NodeHeard(D), now);
        Commit(node, now);

        node.Step(new NodeHeard(D), now).Log.Should().BeNull();
        node.Step(new NodeHeard(B), now).Log.Should().BeNull();
        node.Step(new NodeHeard(A), now).Log.Should().BeNull();
    }

    [Fact]
    public void Non_leader_ignores_the_nodes_it_hears()
    {
        var node = Create(B);

        node.Step(new NodeHeard(D), T0).IsEmpty.Should().BeTrue();
        node.Configuration.Should().Be(ThreeVoters);
    }

    [Fact]
    public void Removed_node_is_answered_with_Removed_and_never_added_back()
    {
        var (node, now) = CommittedLeader();
        node.Step(new ChangeMembership(C, MembershipAction.Remove), now);

        node.Step(new NodeHeard(C), now).IsEmpty.Should().BeTrue("the removal is not committed, so C is neither told nor added");
        Commit(node, now);

        var result = node.Step(new NodeHeard(C), now);

        result.Messages.Should().ContainSingle().Which.Should().Be(new OutboundMessage(C, node.CurrentTerm, new Removed()));
        result.Log.Should().BeNull();
        node.Configuration.Should().Be(new ClusterConfiguration([A, B], [], [C]));
    }

    [Fact]
    public void New_leader_promotes_a_learner_it_inherited_once_it_hears_it()
    {
        var node = Create(A, ThreeVotersOneLearner);
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 1, granted: true), now);
        Commit(node, now);
        node.PendingPromotions.Should().BeEmpty();

        node.Step(new NodeHeard(L), now);
        node.PendingPromotions.Should().Contain(L);
        for (var at = now; at < now + (3 * Timing.ElectionTimeoutMax) && !node.Configuration.IsVoter(L); at += Timing.HeartbeatInterval)
        {
            node.Step(Ack(L, 1, node.Log.LastIndex), at);
            node.Step(Ack(B, 1, node.Log.LastIndex), at);
            node.Step(Tick.Instance, at);
        }

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C, L], [], []));
    }

    [Fact]
    public void Manual_mode_leader_answers_removed_nodes_but_adds_no_one()
    {
        var (node, now) = Leader(replication: Manual);
        Commit(node, now);

        node.Step(new NodeHeard(D), now).IsEmpty.Should().BeTrue();
        node.Configuration.Should().Be(ThreeVoters);

        node.Step(new ChangeMembership(C, MembershipAction.Remove), now);
        Commit(node, now);
        node.Step(new NodeHeard(C), now).Messages.Should().ContainSingle(m => m.To == C && m.Body is Removed);
    }
}
