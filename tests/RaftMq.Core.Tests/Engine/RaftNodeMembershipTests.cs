using System.Collections.Concurrent;
using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// <see cref="IRaftNode.AddMemberAsync"/>, <see cref="IRaftNode.RemoveMemberAsync"/> and
/// <see cref="IRaftNode.MembershipChanged"/> on running nodes.
/// </summary>
public sealed class RaftNodeMembershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Added_node_joins_as_a_learner_catches_up_and_becomes_a_voter()
    {
        await using var kit = new NodeTestKit();

        // Manual mode: otherwise the leader could add the joiner on hearing it, before the test
        // subscribes to its events.
        var (leader, _) = await StartClusterAsync(kit, seed: 1, b => b.WithAutoMembership(false));
        var before = leader.ProposeAsync(KeyValueStateMachine.SetCommand("before", "1"u8), Ct);
        await kit.RunUntilAsync(() => before.IsCompleted, TimeSpan.FromSeconds(5), "the cluster commits a command");

        var state = new KeyValueStateMachine();
        var joiner = await kit.StartAsync(D, ThreeVoters, seed: 40, stateMachine: state, configure: b => b.WithAutoMembership(false));
        joiner.Configuration.IsMember(D).Should().BeFalse();
        var changes = new ConcurrentQueue<MembershipChangedEventArgs>();
        joiner.MembershipChanged += (_, e) => changes.Enqueue(e);

        var add = leader.AddMemberAsync(D, Ct);
        await kit.RunUntilAsync(
            () => add.IsCompleted && kit.Nodes.All(n => n.Configuration.IsVoter(D)),
            TimeSpan.FromSeconds(10),
            "the learner catches up, is promoted, and every node appends the promotion");
        await add;

        leader.Configuration.Should().Be(new ClusterConfiguration([A, B, C, D], [], []));
        joiner.Role.Should().Be(RaftRole.Follower);
        state.TryGetValue("before", out _).Should().BeTrue("the learner received the log");
        await NodeTestKit.EventuallyAsync(() => changes.Count == 2, "the joiner raised one event as a learner and one as a voter");
        changes.Select(c => c.Configuration.IsLearner(D)).Should().Equal(true, false);
        changes.First().PreviousConfiguration.Should().Be(ThreeVoters);
    }

    [Fact]
    public async Task A_second_change_is_refused_until_the_first_commits()
    {
        await using var kit = new NodeTestKit();
        var (leader, storages) = await StartClusterAsync(kit, seed: 2);

        // The leader's own copy of the removal is needed for the new majority of A and B, so the
        // entry cannot commit while its disk holds the write back.
        storages[leader.Id].Block();
        var removed = kit.Nodes.Where(n => n != leader).Max(n => n.Id);
        var first = leader.RemoveMemberAsync(removed, Ct);
        await kit.SettleAsync();
        first.IsCompleted.Should().BeFalse();
        leader.Configuration.IsMember(removed).Should().BeFalse("a configuration takes effect when appended");

        var second = leader.AddMemberAsync(D, Ct);
        await second.Invoking(t => t).Should().ThrowAsync<MembershipChangeInProgressException>();
        var third = leader.RemoveMemberAsync(kit.Nodes.Single(n => n != leader && n.Id != removed).Id, Ct);
        await third.Invoking(t => t).Should().ThrowAsync<MembershipChangeInProgressException>();

        storages[leader.Id].Release();
        await kit.RunUntilAsync(() => first.IsCompleted, TimeSpan.FromSeconds(5), "the first change commits once the leader's disk catches up");
        await first;

        var retried = leader.AddMemberAsync(D, Ct);
        await kit.SettleAsync();
        leader.Configuration.IsLearner(D).Should().BeTrue("the next change is accepted once the first committed");
        retried.IsFaulted.Should().BeFalse();
    }

    [Fact]
    public async Task Leader_that_removes_itself_steps_down_and_the_others_elect_a_new_leader()
    {
        await using var kit = new NodeTestKit();
        var (leader, _) = await StartClusterAsync(kit, seed: 3);

        var remove = leader.RemoveMemberAsync(leader.Id, Ct);
        await kit.RunUntilAsync(
            () => remove.IsCompleted && kit.Leaders.Count() == 1 && !leader.IsLeader,
            TimeSpan.FromSeconds(10),
            "the removal commits, the old leader steps down and the other two elect a leader");
        await remove;

        leader.Role.Should().Be(RaftRole.Follower);
        var next = kit.Leaders.Single();
        next.Configuration.Voters.Should().HaveCount(2).And.NotContain(leader.Id);
        var proposal = next.ProposeAsync(KeyValueStateMachine.SetCommand("after", "1"u8), Ct);
        await kit.RunUntilAsync(() => proposal.IsCompleted, TimeSpan.FromSeconds(5), "the two remaining voters commit");
        await proposal;
    }

    [Fact]
    public async Task Follower_refuses_a_change_and_names_the_leader()
    {
        await using var kit = new NodeTestKit();
        var (leader, _) = await StartClusterAsync(kit, seed: 4);
        var follower = kit.Nodes.First(n => n != leader);

        var error = await follower.Invoking(f => f.AddMemberAsync(D, Ct)).Should().ThrowAsync<NotLeaderException>();
        error.Which.LeaderId.Should().Be(leader.Id);
        await follower.Invoking(f => f.RemoveMemberAsync(D, Ct)).Should().ThrowAsync<NotLeaderException>();
        await follower.Invoking(f => f.AddMemberAsync(default, Ct)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Change_waiting_to_commit_fails_with_NotLeader_when_the_leader_loses_its_quorum()
    {
        await using var kit = new NodeTestKit();
        var (leader, storages) = await StartClusterAsync(kit, seed: 5);
        storages[leader.Id].Block();
        var remove = leader.RemoveMemberAsync(kit.Nodes.First(n => n != leader).Id, Ct);
        await kit.SettleAsync();

        kit.Hub.Partition([leader.Id], kit.Nodes.Where(n => n != leader).Select(n => n.Id));
        await kit.RunUntilAsync(() => remove.IsCompleted, TimeSpan.FromSeconds(5), "CheckQuorum makes the cut-off leader step down");
        storages[leader.Id].Release();

        await remove.Invoking(t => t).Should().ThrowAsync<NotLeaderException>();
    }

    internal static async Task<(RaftNode Leader, Dictionary<NodeId, GatedStorage> Storages)> StartClusterAsync(NodeTestKit kit, int seed, Action<RaftNodeBuilder>? configure = null)
    {
        var storages = new Dictionary<NodeId, GatedStorage>();
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            storages[id] = new GatedStorage();
            await kit.StartAsync(id, ThreeVoters, storages[id], seed: (seed * 10) + i, configure: configure);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "three nodes elect a leader");
        var leader = kit.Leaders.Single();
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.CommitIndex >= 1), TimeSpan.FromSeconds(5), "the leader's no-op commits everywhere");
        return (leader, storages);
    }
}
