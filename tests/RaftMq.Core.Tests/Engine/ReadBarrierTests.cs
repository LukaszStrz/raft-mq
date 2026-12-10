using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// <see cref="IRaftNode.ReadBarrierAsync"/> on running nodes: the acceptance criteria of T17.
/// </summary>
public sealed class ReadBarrierTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Single_voter_passes_the_barrier_at_once()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, new ClusterConfiguration([A], [], []));
        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, Limit, "the single voter elects itself and commits its no-op");
        await node.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);

        await node.ReadBarrierAsync(TestContext.Current.CancellationToken).WaitAsync(Limit, TestContext.Current.CancellationToken);

        node.AppliedIndex.Should().Be(2);
    }

    [Fact]
    public async Task Follower_sees_every_write_committed_before_its_barrier()
    {
        await using var kit = new NodeTestKit();
        var states = new[] { new KeyValueStateMachine(), new KeyValueStateMachine(), new KeyValueStateMachine() };
        await StartThreeAsync(kit, states);
        var leader = kit.Leaders.Single();
        var follower = kit.Nodes.First(n => !n.IsLeader);
        var followerState = states[kit.Nodes.IndexOf(follower)];

        await leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken)
            .WaitAsync(Limit, TestContext.Current.CancellationToken);
        followerState.TryGetValue("k", out _).Should().BeFalse("the follower learns of the commit only with the next heartbeat");

        var barrier = follower.ReadBarrierAsync(TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => barrier.IsCompleted, Limit, "the leader confirms the read and the follower applies up to it");

        await barrier;
        followerState.TryGetValue("k", out var value).Should().BeTrue();
        value.ToArray().Should().Equal("v"u8.ToArray());
    }

    [Fact]
    public async Task Leader_passes_the_barrier_after_a_majority_answers()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit);
        var leader = kit.Leaders.Single();

        var barrier = leader.ReadBarrierAsync(TestContext.Current.CancellationToken);
        await kit.SettleAsync();

        barrier.IsCompletedSuccessfully.Should().BeTrue("the followers answer the read round without waiting for a timer");
    }

    [Fact]
    public async Task Deposed_leader_cannot_complete_a_read_barrier()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit);
        var old = kit.Leaders.Single();
        var others = kit.Nodes.Where(n => n != old).ToList();

        kit.Hub.Partition([old.Id], others.Select(n => n.Id));
        await kit.RunUntilAsync(() => others.Any(n => n.IsLeader), Limit, "the majority elects a new leader");
        var fresh = others.Single(n => n.IsLeader);
        await fresh.ProposeAsync(KeyValueStateMachine.SetCommand("k", "new"u8), TestContext.Current.CancellationToken)
            .WaitAsync(Limit, TestContext.Current.CancellationToken);

        // The old leader may not have noticed yet; either way its barrier must fail.
        var barrier = old.ReadBarrierAsync(TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => barrier.IsCompleted, Limit, "the old leader gives up the read when it loses its quorum");

        var wait = () => barrier;
        await wait.Should().ThrowAsync<NotLeaderException>();
        old.AppliedIndex.Should().BeLessThan(fresh.CommitIndex, "the old leader never saw the new write");
    }

    [Fact]
    public async Task Node_without_a_known_leader_fails_the_barrier()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, ThreeVoters);

        var barrier = () => node.ReadBarrierAsync(TestContext.Current.CancellationToken);

        (await barrier.Should().ThrowAsync<NotLeaderException>()).Which.LeaderId.Should().BeNull();
    }

    [Fact]
    public async Task Cancelled_barrier_stops_waiting()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit);
        var follower = kit.Nodes.First(n => !n.IsLeader);
        kit.Hub.Partition([follower.Id], kit.Nodes.Where(n => n != follower).Select(n => n.Id));
        using var cancel = new CancellationTokenSource();

        var barrier = follower.ReadBarrierAsync(cancel.Token);
        await kit.SettleAsync();
        barrier.IsCompleted.Should().BeFalse("the leader cannot answer");
        await cancel.CancelAsync();

        var wait = () => barrier;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Disposed_node_fails_its_barrier()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit);
        var follower = kit.Nodes.First(n => !n.IsLeader);
        kit.Hub.Partition([follower.Id], kit.Nodes.Where(n => n != follower).Select(n => n.Id));
        var barrier = follower.ReadBarrierAsync(TestContext.Current.CancellationToken);
        await kit.SettleAsync();

        await kit.StopAsync(follower);

        var wait = () => barrier;
        await wait.Should().ThrowAsync<ObjectDisposedException>();
        var again = () => follower.ReadBarrierAsync(TestContext.Current.CancellationToken);
        await again.Should().ThrowAsync<ObjectDisposedException>();
    }

    private static async Task StartThreeAsync(NodeTestKit kit, KeyValueStateMachine[]? machines = null)
    {
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: 10 + i, stateMachine: machines?[i]);
        }

        await kit.RunUntilAsync(
            () => kit.Leaders.Count() == 1 && kit.Nodes.All(n => n.LeaderId == kit.Leaders.Single().Id && n.CommitIndex >= 1),
            Limit,
            "three nodes elect a leader and commit its no-op");
    }
}
