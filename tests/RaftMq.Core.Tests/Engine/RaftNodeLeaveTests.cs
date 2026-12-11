using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// <see cref="IRaftNode.LeaveAsync"/> on running nodes: the leader removes the leaving node, which
/// wipes its storage and stops; a leaving leader hands leadership over first; and the cluster keeps
/// serving.
/// </summary>
public sealed class RaftNodeLeaveTests
{
    private static readonly RaftStorageState Wiped = new(0, null, 1, 0, 0, null, null, null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Leaving_follower_is_removed_wipes_its_storage_and_the_cluster_keeps_serving()
    {
        await using var kit = new NodeTestKit();
        var (leader, storages) = await RaftNodeMembershipTests.StartClusterAsync(kit, seed: 21);
        var follower = kit.Nodes.First(n => n != leader);

        var leave = follower.LeaveAsync(Ct);
        await kit.RunUntilAsync(() => leave.IsCompleted, TimeSpan.FromSeconds(5), "the leader removes the follower and tells it");
        await leave;

        follower.IsRemoved.Should().BeTrue();
        leader.Configuration.Should().Be(new ClusterConfiguration(ThreeVoters.Voters.Remove(follower.Id), [], [follower.Id]));
        (await storages[follower.Id].LoadAsync(Ct)).Should().BeEquivalentTo(Wiped);
        await follower.LeaveAsync(Ct);

        var propose = leader.ProposeAsync(KeyValueStateMachine.SetCommand("after", "1"u8), Ct);
        await kit.RunUntilAsync(() => propose.IsCompleted, TimeSpan.FromSeconds(5), "the two remaining voters commit");
        await propose;
    }

    [Fact]
    public async Task Leaving_leader_hands_leadership_over_and_is_removed_without_an_election_timeout()
    {
        await using var kit = new NodeTestKit();
        var (leader, storages) = await RaftNodeMembershipTests.StartClusterAsync(kit, seed: 22);
        var term = leader.Term;
        var others = kit.Nodes.Where(n => n != leader).ToList();

        var leave = leader.LeaveAsync(Ct);
        await kit.RunUntilAsync(() => leave.IsCompleted, TimeSpan.FromSeconds(5), "the leader hands over and the new leader removes it");
        await leave;

        var successor = others.Should().ContainSingle(n => n.IsLeader).Subject;
        successor.Term.Should().Be(term + 1, "the transfer target won the next term at once");
        successor.Configuration.Should().Be(new ClusterConfiguration(ThreeVoters.Voters.Remove(leader.Id), [], [leader.Id]));
        leader.IsRemoved.Should().BeTrue();
        (await storages[leader.Id].LoadAsync(Ct)).Should().BeEquivalentTo(Wiped);

        var propose = successor.ProposeAsync(KeyValueStateMachine.SetCommand("after", "1"u8), Ct);
        await kit.RunUntilAsync(() => propose.IsCompleted, TimeSpan.FromSeconds(5), "the cluster keeps serving");
        await propose;
    }

    [Fact]
    public async Task Leave_without_a_reachable_leader_times_out_and_the_node_stays_a_member()
    {
        await using var kit = new NodeTestKit();
        var (leader, _) = await RaftNodeMembershipTests.StartClusterAsync(kit, seed: 23);
        var follower = kit.Nodes.First(n => n != leader);
        kit.Hub.Partition([follower.Id], kit.Nodes.Where(n => n != follower).Select(n => n.Id));

        var leave = follower.LeaveAsync(Ct);
        await kit.RunUntilAsync(() => leave.IsCompleted, Timing.LeaveTimeout + (Timing.DiscoveryHeartbeatInterval * 2), "the leave gives up");

        await leave.Invoking(t => t).Should().ThrowAsync<TimeoutException>();
        follower.IsRemoved.Should().BeFalse();
        leader.Configuration.IsVoter(follower.Id).Should().BeTrue();

        // Healed, it gave up: nobody removes it.
        kit.Hub.HealPartitions();
        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval * 3);
        leader.Configuration.IsVoter(follower.Id).Should().BeTrue();
        follower.IsRemoved.Should().BeFalse();
    }

    [Fact]
    public async Task Only_voter_cannot_leave()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, new ClusterConfiguration([A], [], []));
        await kit.RunUntilAsync(() => node.IsLeader, TimeSpan.FromSeconds(5), "the single voter elects itself");

        await node.Invoking(n => n.LeaveAsync(Ct)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*only voter*");
        node.IsRemoved.Should().BeFalse();
    }

    [Fact]
    public async Task Node_that_is_still_discovering_wipes_its_storage_and_stops()
    {
        await using var kit = new NodeTestKit();
        var storage = new GatedStorage();
        var node = await kit.StartAsync(A, null, storage);
        await kit.SettleAsync();

        await node.LeaveAsync(Ct);

        node.IsRemoved.Should().BeTrue();
        await node.Completion.WaitAsync(Ct);
        (await storage.LoadAsync(Ct)).Should().BeEquivalentTo(Wiped);
        await node.Invoking(n => n.ReadBarrierAsync(Ct)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*left before it joined*");
    }

    [Fact]
    public async Task Leave_on_a_disposed_node_throws()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, ThreeVoters);
        await kit.StopAsync(node);

        await node.Invoking(n => n.LeaveAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
    }
}
