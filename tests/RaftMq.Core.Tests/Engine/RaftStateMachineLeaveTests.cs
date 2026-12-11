using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Graceful leave on one state machine: the leader removes a node it hears leave
/// (<see cref="LeaveHeard"/>), and a leaving leader (<see cref="StartLeave"/>) hands leadership
/// over first, or removes itself if that fails.
/// </summary>
public sealed class RaftStateMachineLeaveTests
{
    [Fact]
    public void Leader_removes_and_tombstones_a_node_that_leaves_and_tells_it_once_committed()
    {
        var (node, now) = CommittedLeader();

        var result = node.Step(new LeaveHeard(C), now);

        var entry = result.Log!.Entries.Should().ContainSingle().Subject;
        ConfigurationPayload.Decode(entry.Payload.Span).Should().Be(new ClusterConfiguration([A, B], [], [C]));

        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);
        var committed = node.Step(Ack(B, node.CurrentTerm, node.Log.LastIndex), now);
        committed.Messages.Should().Contain(m => m.To == C && m.Body is Removed);
    }

    [Fact]
    public void Leave_heard_while_a_change_is_in_progress_is_done_on_a_later_heartbeat()
    {
        var (node, now) = Leader();

        node.Step(new LeaveHeard(C), now).Log.Should().BeNull("the leader's first entry is not committed yet");
        Commit(node, now);
        var later = now + Timing.HeartbeatInterval;
        node.Step(Tick.Instance, later);

        node.Configuration.Should().Be(new ClusterConfiguration([A, B], [], [C]));
    }

    [Fact]
    public void Leaver_that_goes_silent_before_the_leader_can_remove_it_is_forgotten()
    {
        // The node gave up leaving (or crashed) while the leader could not change the
        // configuration yet: it must not be removed later, after its caller was told it stayed.
        var (node, now) = Leader();
        node.Step(new LeaveHeard(C), now).Log.Should().BeNull("the leader's first entry is not committed yet");

        var at = now;
        while (at < now + (Timing.DiscoveryHeartbeatInterval * 3))
        {
            at += Timing.HeartbeatInterval;
            node.Step(Ack(B, node.CurrentTerm, 0), at);
            node.Step(Tick.Instance, at);
        }

        Commit(node, at);
        node.Step(Tick.Instance, at + Timing.HeartbeatInterval);

        node.Role.Should().Be(RaftRole.Leader);
        node.Configuration.Should().Be(ThreeVoters, "C stopped asking to leave");
    }

    [Fact]
    public void Node_that_leaves_without_being_a_member_is_tombstoned_so_it_is_never_added()
    {
        var (node, now) = CommittedLeader();

        node.Step(new LeaveHeard(D), now);
        Commit(node, now);
        node.Step(new NodeHeard(D), now).Log.Should().BeNull();

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [], [D]));
    }

    [Fact]
    public void Leader_does_not_add_a_node_whose_leave_waits()
    {
        var (node, now) = Leader();
        node.Step(new LeaveHeard(D), now);
        Commit(node, now);

        node.Step(new NodeHeard(D), now).Log.Should().BeNull("the node asked to leave");
        node.Configuration.IsMember(D).Should().BeFalse();
    }

    [Fact]
    public void Node_whose_removal_committed_is_told_again_when_it_still_asks_to_leave()
    {
        var (node, now) = CommittedLeader();
        node.Step(new LeaveHeard(C), now);
        Commit(node, now);

        var again = node.Step(new LeaveHeard(C), now);

        again.Messages.Should().ContainSingle().Which.Should().Match<OutboundMessage>(m => m.To == C && m.Body is Removed);
        again.Log.Should().BeNull();
    }

    [Fact]
    public void Follower_ignores_leaves_and_only_marks_itself_leaving()
    {
        var node = Create(B);

        node.Step(new LeaveHeard(C), T0).IsEmpty.Should().BeTrue();
        node.Step(StartLeave.Instance, T0).IsEmpty.Should().BeTrue();
        node.IsLeaving.Should().BeTrue();

        node.Step(StopLeave.Instance, T0);
        node.IsLeaving.Should().BeFalse();
    }

    [Fact]
    public void Leaving_leader_hands_leadership_to_a_voter_first()
    {
        var (node, now) = CommittedLeader();

        var result = node.Step(StartLeave.Instance, now);

        node.IsLeaving.Should().BeTrue();
        node.TransferTarget.Should().Be(B, "B holds the whole log");
        result.Messages.Should().Contain(m => m.To == B && m.Body is TimeoutNow);
        result.Log.Should().BeNull("the leader removes itself only if the transfer fails");
    }

    [Fact]
    public void Leaving_leader_removes_itself_when_the_transfer_fails_and_is_removed_once_it_commits()
    {
        var (node, now) = CommittedLeader();
        node.Step(StartLeave.Instance, now);

        // B never starts its election, so the transfer is abandoned; B keeps answering meanwhile.
        var at = now;
        while (node.Configuration.IsMember(A))
        {
            at += Timing.HeartbeatInterval;
            at.Should().BeBefore(now + (2 * Timing.ElectionTimeoutMin), "the leader removes itself once the transfer is abandoned");
            node.Step(Ack(B, node.CurrentTerm, node.Log.LastIndex), at);
            node.Step(Tick.Instance, at);
        }

        node.Configuration.Should().Be(new ClusterConfiguration([B, C], [], [A]));
        node.Role.Should().Be(RaftRole.Leader, "it leads until its removal commits");

        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), at);
        node.Step(Ack(B, node.CurrentTerm, node.Log.LastIndex), at);
        node.Step(Ack(C, node.CurrentTerm, node.Log.LastIndex), at);

        node.IsRemoved.Should().BeTrue();
    }

    [Fact]
    public void Leaving_leader_that_is_the_only_voter_waits()
    {
        var node = Create(A, new ClusterConfiguration([A], [L], []));
        var now = node.NextDeadline;
        for (var i = 0; i < 3 && node.Role != RaftRole.Leader; i++)
        {
            node.Step(Tick.Instance, now);
        }

        node.Role.Should().Be(RaftRole.Leader, "a single voter elects itself");
        node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), now);

        node.Step(StartLeave.Instance, now).Log.Should().BeNull();
        node.Step(Tick.Instance, now + Timing.HeartbeatInterval).Log.Should().BeNull("there is no voter to hand the cluster to");

        node.Configuration.IsVoter(A).Should().BeTrue();
    }
}
