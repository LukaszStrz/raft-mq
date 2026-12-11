using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;
using static RaftMq.Tests.Engine.RaftNodeMembershipTests;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Automatic membership on running nodes: the leader adds the nodes it hears on the control
/// channel and promotes them, unless <see cref="RaftNodeBuilder.WithAutoMembership"/> turns it off.
/// </summary>
public sealed class RaftNodeAutoMembershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Fourth_and_fifth_nodes_become_voters_without_being_added()
    {
        await using var kit = new NodeTestKit();
        await StartClusterAsync(kit, seed: 1);

        // The joiners know the cluster's voters only to share its incarnation; they are not members.
        await kit.StartAsync(D, ThreeVoters, seed: 40);
        await kit.StartAsync(E, ThreeVoters, seed: 50);

        await kit.RunUntilAsync(
            () => kit.Nodes.All(n => n.Configuration.Voters.Count == 5 && n.Configuration.Learners.IsEmpty),
            TimeSpan.FromSeconds(30),
            "the leader hears both joiners, adds them as learners and promotes them once caught up");

        kit.Nodes.Should().AllSatisfy(n => n.Configuration.Should().Be(Five()));
        var proposal = kit.Leaders.Single().ProposeAsync(KeyValueStateMachine.SetCommand("five", "1"u8), Ct);
        await kit.RunUntilAsync(() => proposal.IsCompleted, TimeSpan.FromSeconds(5), "the five voters commit");
        await proposal;
    }

    [Fact]
    public async Task Manual_mode_leader_adds_no_one_but_still_discovers_nodes()
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: 20 + i, configure: b => b.WithAutoMembership(false));
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "three nodes elect a leader");
        var leader = kit.Leaders.Single();
        await kit.StartAsync(D, ThreeVoters, seed: 40, configure: b => b.WithAutoMembership(false));

        await kit.RunForAsync(TimeSpan.FromSeconds(10));

        leader.DiscoveredNodes.Should().Contain(n => n.Id == D);
        kit.Nodes.Should().AllSatisfy(n => n.Configuration.Should().Be(ThreeVoters));

        var add = leader.AddMemberAsync(D, Ct);
        await kit.RunUntilAsync(() => add.IsCompleted, TimeSpan.FromSeconds(10), "the application still adds nodes by hand");
        await add;
        leader.Configuration.IsVoter(D).Should().BeTrue();
    }

    [Fact]
    public async Task Leader_adds_a_discovering_node_but_not_one_of_another_incarnation()
    {
        await using var kit = new NodeTestKit();
        var (leader, _) = await StartClusterAsync(kit, seed: 3);
        var discovering = await kit.StartPeerAsync(D);
        var foreign = await kit.StartPeerAsync(E);

        await foreign.BroadcastAsync(5, new Heartbeat(true, [], [], []), "another-incarnation");
        await discovering.BroadcastAsync(0, new Heartbeat(false, [], [], []), string.Empty);
        await kit.RunUntilAsync(() => leader.Configuration.IsLearner(D), TimeSpan.FromSeconds(5), "the leader adds the discovering node");

        // Once the entry adding D has committed, the leader could add E too: it still must not.
        await kit.RunForAsync(TimeSpan.FromSeconds(2));
        await foreign.BroadcastAsync(5, new Heartbeat(true, [], [], []), "another-incarnation");
        await kit.RunForAsync(TimeSpan.FromSeconds(2));

        leader.Configuration.IsMember(E).Should().BeFalse("a node of another incarnation formed a cluster of its own");
        leader.DiscoveredNodes.Should().Contain(n => n.Id == E);
    }
}
