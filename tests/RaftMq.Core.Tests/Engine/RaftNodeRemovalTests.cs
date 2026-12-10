using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Removed nodes on running nodes: told once the removal commits, they wipe their storage and stop,
/// and a removed node that comes back is answered with <see cref="Removed"/> instead of being heard.
/// </summary>
public sealed class RaftNodeRemovalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Removed_follower_wipes_its_storage_and_stops()
    {
        await using var kit = new NodeTestKit();
        var (leader, storages) = await RaftNodeMembershipTests.StartClusterAsync(kit, seed: 11);
        var follower = kit.Nodes.First(n => n != leader);

        var remove = leader.RemoveMemberAsync(follower.Id, Ct);
        await kit.RunUntilAsync(() => remove.IsCompleted && follower.IsRemoved, TimeSpan.FromSeconds(5), "the removal commits and the leader tells the follower");
        await remove;
        await follower.Completion.WaitAsync(Ct);

        leader.Configuration.IsTombstoned(follower.Id).Should().BeTrue();
        var state = await storages[follower.Id].LoadAsync(Ct);
        state.Should().BeEquivalentTo(new RaftStorageState(0, null, 1, 0, 0, null, null, null), "the removed node wiped its storage");
        follower.Role.Should().Be(RaftRole.Follower);
        follower.LeaderId.Should().BeNull();
        var propose = () => follower.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await propose.Should().ThrowAsync<InvalidOperationException>().WithMessage("*removed from the cluster*");
        await follower.Invoking(f => f.ReadBarrierAsync(Ct)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*removed from the cluster*");
    }

    [Fact]
    public async Task Removed_node_that_missed_its_removal_is_told_when_it_comes_back_and_disrupts_nothing()
    {
        await using var kit = new NodeTestKit();
        var (leader, storages) = await RaftNodeMembershipTests.StartClusterAsync(kit, seed: 12);
        var cutOff = kit.Nodes.First(n => n != leader);
        var others = kit.Nodes.Where(n => n != cutOff).ToList();

        // The node is cut off while its removal commits, so the leader's Removed is lost, and it
        // campaigns in ever higher terms meanwhile.
        kit.Hub.Partition([cutOff.Id], others.Select(n => n.Id));
        var remove = leader.RemoveMemberAsync(cutOff.Id, Ct);
        await kit.RunUntilAsync(() => remove.IsCompleted, TimeSpan.FromSeconds(5), "the two others commit the removal");
        await kit.RunForAsync(Timing.ElectionTimeoutMax * 3);
        cutOff.IsRemoved.Should().BeFalse();
        var term = leader.Term;

        kit.Hub.HealPartitions();
        await kit.RunUntilAsync(() => cutOff.IsRemoved, TimeSpan.FromSeconds(5), "the node's next campaign is answered with Removed");
        await kit.RunForAsync(Timing.ElectionTimeoutMax * 2);

        leader.IsLeader.Should().BeTrue("the removed node's campaign is ignored");
        others.Should().AllSatisfy(n => n.Term.Should().Be(term, "the removed node's higher term is ignored"));
        (await storages[cutOff.Id].LoadAsync(Ct)).CurrentTerm.Should().Be(0);
    }

    [Fact]
    public async Task Leader_answers_a_tombstoned_nodes_discovery_heartbeat_with_Removed()
    {
        // A removed learner never sends Raft messages; only its discovery heartbeats reach the leader.
        var withTombstone = new ClusterConfiguration([A, B, C], [], [E]);
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, withTombstone, seed: 130 + i);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "three nodes elect a leader");
        var leader = kit.Leaders.Single();
        var removed = await kit.StartPeerAsync(E);

        await removed.BroadcastAsync(0, new Heartbeat(false, [], [], []), string.Empty);
        await kit.SettleAsync();

        removed.Received.Should().ContainSingle().Which.Should().Match<Envelope>(e => e.Body is Removed && e.From == leader.Id);
    }

    [Fact]
    public async Task Node_restarted_after_its_removal_committed_wipes_its_storage_at_start()
    {
        var storage = new InMemoryStorage();
        var withoutC = new ClusterConfiguration([A, B], [], [C]);
        await storage.SaveConfigurationAsync(new PersistedConfiguration("test", ThreeVoters), Ct);
        await storage.SaveTermAndVoteAsync(1, null, Ct);
        using (var snapshot = new MemoryStream())
        {
            SnapshotFormat.WriteHeader(snapshot, new ClientSessions(Timing.ClientSessionTimeout));
            await new KeyValueStateMachine().CreateSnapshotAsync(snapshot, Ct);
            snapshot.Position = 0;
            await storage.SaveSnapshotAsync(new SnapshotMetadata(2, 1, withoutC), snapshot, Ct);
        }

        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(C, ThreeVoters, storage);
        await node.Completion.WaitAsync(Ct);

        node.IsRemoved.Should().BeTrue();
        (await storage.LoadAsync(Ct)).Snapshot.Should().BeNull();
    }
}
