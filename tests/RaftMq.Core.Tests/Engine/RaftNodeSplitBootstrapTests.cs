using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Two clusters of the same name that formed apart (a split bootstrap) over the InMemory transport:
/// the one whose set sorts last dissolves through its own log when it holds no data, and its members
/// give up their identities; with data it records the split, reports it and keeps running, and its
/// members never give up their identities, even when cut off from their leader.
/// </summary>
public sealed class RaftNodeSplitBootstrapTests
{
    private static readonly NodeId F = NodeId.Parse("00000000000000000000000000000006");
    private static readonly NodeId G = NodeId.Parse("00000000000000000000000000000007");
    private static readonly ClusterConfiguration First = ThreeVoters;
    private static readonly ClusterConfiguration Second = new([D, E, F], [], []);
    private static readonly string FirstIncarnation = RaftNode.IncarnationOf(First);
    private static readonly string SecondIncarnation = RaftNode.IncarnationOf(Second);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleNodeTimeout = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cluster_without_data_dissolves_and_its_nodes_join_the_other_one_as_new_nodes()
    {
        await using var kit = new NodeTestKit();
        var storages = await StartBothAsync(kit, seed: 1);
        var second = kit.Nodes.Where(n => Second.IsVoter(n.Id)).ToList();

        await kit.RunUntilAsync(() => second.All(n => n.IsDissolved), Limit, "the second cluster dissolves once its leader hears the first one's");
        foreach (var node in second)
        {
            await node.Completion.WaitAsync(Ct);
            var state = await storages[node.Id].LoadAsync(Ct);
            state.Should().BeEquivalentTo(new RaftStorageState(0, null, 1, 0, 0, null, null, null), "node {0} wiped its storage", node.Id);
            var propose = () => node.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
            await propose.Should().ThrowAsync<InvalidOperationException>().WithMessage("*dissolved*");
        }

        var first = kit.Nodes.Where(n => First.IsVoter(n.Id)).ToList();
        first.Should().AllSatisfy(n => n.IsRemoved.Should().BeFalse());
        first.Should().ContainSingle(n => n.IsLeader);

        // The host starts a new node, with a new id, in place of a dissolved one: it joins the first cluster.
        var replacement = await kit.StartAsync(G, null, seed: 7);
        await kit.RunUntilAsync(() => first.All(n => n.Configuration.IsVoter(G)), Limit, "the new node joins the first cluster and is promoted");
        replacement.GetStatus().SplitBootstrapIncarnations.Should().BeEmpty();
    }

    [Fact]
    public async Task Cluster_with_data_records_the_split_keeps_running_and_its_cut_off_member_keeps_its_identity()
    {
        await using var kit = new NodeTestKit();
        kit.Hub.Partition(First.Voters, Second.Voters);
        var storages = await StartBothAsync(kit, seed: 2);
        var second = kit.Nodes.Where(n => Second.IsVoter(n.Id)).ToList();

        // The second cluster applies a command before it hears the first.
        await kit.RunUntilAsync(() => second.Count(n => n.IsLeader) == 1, Limit, "the second cluster elects a leader");
        var leader = second.Single(n => n.IsLeader);
        var command = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await kit.RunUntilAsync(() => command.IsCompleted && second.All(n => n.AppliedIndex == leader.CommitIndex), Limit, "the command applies on every member");
        await command;

        kit.Hub.HealPartitions();
        await kit.RunUntilAsync(
            () => second.All(n => n.GetStatus().SplitBootstrapIncarnations.SequenceEqual([FirstIncarnation])),
            Limit,
            "the Dissolve is rejected and every member records the split");
        kit.Nodes.Should().AllSatisfy(n => n.IsRemoved.Should().BeFalse());
        kit.Nodes.Where(n => First.IsVoter(n.Id)).Should().AllSatisfy(n => n.GetStatus().SplitBootstrapIncarnations.Should().BeEmpty());

        // Proposals go on, and the leader never dissolves again for the recorded incarnation.
        leader = second.Single(n => n.IsLeader);
        var after = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "w"u8), Ct);
        await kit.RunUntilAsync(() => after.IsCompleted, Limit, "the next command commits");
        await after;
        await kit.RunForAsync(TimeSpan.FromSeconds(5));
        (await DissolveEntriesAsync(storages[leader.Id])).Should().ContainSingle();

        // A member cut off from its own cluster still hears the first cluster's leader, but it holds
        // data and the recorded split, so it never gives up its identity.
        var cutOff = second.First(n => !n.IsLeader);
        foreach (var peer in second.Where(n => n != cutOff))
        {
            kit.Hub.BlockLink(cutOff.Id, peer.Id);
            kit.Hub.BlockLink(peer.Id, cutOff.Id);
        }

        await kit.RunForAsync(StaleNodeTimeout * 3, TimeSpan.FromMilliseconds(200));
        cutOff.IsRemoved.Should().BeFalse();
    }

    [Fact]
    public async Task Member_that_missed_the_committed_Dissolve_gives_up_its_identity_after_StaleNodeTimeout()
    {
        await using var kit = new NodeTestKit();
        kit.Hub.Partition(First.Voters, Second.Voters);
        await StartBothAsync(kit, seed: 3);
        var second = kit.Nodes.Where(n => Second.IsVoter(n.Id)).ToList();
        await kit.RunUntilAsync(() => second.Count(n => n.IsLeader) == 1, Limit, "the second cluster elects a leader");

        // One member is cut off from its own cluster just as it starts hearing the first one.
        var cutOff = second.First(n => !n.IsLeader);
        kit.Hub.HealPartitions();
        foreach (var peer in second.Where(n => n != cutOff))
        {
            kit.Hub.BlockLink(cutOff.Id, peer.Id);
            kit.Hub.BlockLink(peer.Id, cutOff.Id);
        }

        var cut = kit.Time.GetUtcNow();
        await kit.RunUntilAsync(() => second.Where(n => n != cutOff).All(n => n.IsDissolved), Limit, "the other two commit and apply the Dissolve");
        cutOff.IsRemoved.Should().BeFalse("it heard its own leader less than StaleNodeTimeout ago");

        await kit.RunUntilAsync(() => cutOff.IsDissolved, Limit, "the cut-off member gives up its identity on its own");
        (kit.Time.GetUtcNow() - cut).Should().BeGreaterThanOrEqualTo(StaleNodeTimeout);
        var propose = () => cutOff.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await propose.Should().ThrowAsync<InvalidOperationException>().WithMessage("*dissolved*");
    }

    [Fact]
    public async Task Member_that_restarts_cut_off_with_a_command_in_its_log_keeps_its_identity()
    {
        await using var kit = new NodeTestKit();
        kit.Hub.Partition(First.Voters, Second.Voters);
        var storages = await StartBothAsync(kit, seed: 4);
        var second = kit.Nodes.Where(n => Second.IsVoter(n.Id)).ToList();

        // The second cluster commits a command before it hears the first.
        await kit.RunUntilAsync(() => second.Count(n => n.IsLeader) == 1, Limit, "the second cluster elects a leader");
        var leader = second.Single(n => n.IsLeader);
        var command = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await kit.RunUntilAsync(() => command.IsCompleted && second.All(n => n.AppliedIndex == leader.CommitIndex), Limit, "the command applies on every member");
        await command;

        // A member restarts cut off from its own cluster: the command is in its log, but it does not
        // know the commit index, so it applied nothing yet. It still holds data and must keep its identity.
        var member = second.First(n => !n.IsLeader);
        await kit.StopAsync(member);
        kit.Hub.HealPartitions();
        foreach (var peer in second.Where(n => n != member))
        {
            kit.Hub.BlockLink(member.Id, peer.Id);
            kit.Hub.BlockLink(peer.Id, member.Id);
        }

        var restarted = await kit.StartAsync(member.Id, Second, storages[member.Id], seed: 49, configure: b => b.WithTiming(RaftTimingOptions.Default with { StaleNodeTimeout = StaleNodeTimeout }));
        await kit.RunForAsync(StaleNodeTimeout * 3, TimeSpan.FromMilliseconds(200));
        restarted.AppliedIndex.Should().Be(0, "the node never learned the commit index");
        restarted.IsRemoved.Should().BeFalse("its log holds a command its cluster may have committed");
        restarted.GetStatus().SplitBootstrapIncarnations.Should().Equal(
            [FirstIncarnation], "it can't tell whether its cluster dissolved, so it reports the split while cut off");

        // Once it can reach its own cluster again, it learns the rejected Dissolve and records the split.
        foreach (var peer in second.Where(n => n != member))
        {
            kit.Hub.UnblockLink(member.Id, peer.Id);
            kit.Hub.UnblockLink(peer.Id, member.Id);
        }

        await kit.RunUntilAsync(
            () => restarted.GetStatus().SplitBootstrapIncarnations.SequenceEqual([FirstIncarnation]),
            Limit,
            "the restarted member learns the rejected Dissolve and records the split");
        restarted.IsRemoved.Should().BeFalse();
    }

    [Fact]
    public async Task Member_cut_off_with_an_uncommitted_command_reports_the_split_once_its_cluster_dissolved()
    {
        await using var kit = new NodeTestKit();
        kit.Hub.Partition(First.Voters, Second.Voters);
        await StartBothAsync(kit, seed: 5);
        var second = kit.Nodes.Where(n => Second.IsVoter(n.Id)).ToList();
        await kit.RunUntilAsync(() => second.Count(n => n.IsLeader) == 1, Limit, "the second cluster elects a leader");

        // The leader is cut off from its own cluster and appends a command that can never commit.
        var cutOff = second.Single(n => n.IsLeader);
        var peers = second.Where(n => n != cutOff).ToList();
        foreach (var peer in peers)
        {
            kit.Hub.BlockLink(cutOff.Id, peer.Id);
            kit.Hub.BlockLink(peer.Id, cutOff.Id);
        }

        var command = cutOff.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await kit.RunUntilAsync(() => cutOff.GetStatus().LastLogIndex > cutOff.CommitIndex, Limit, "the cut-off leader appends the command");

        // The two others elect a leader, hear the first cluster, and dissolve: they applied no command.
        kit.Hub.HealPartitions();
        foreach (var peer in peers)
        {
            kit.Hub.BlockLink(cutOff.Id, peer.Id);
            kit.Hub.BlockLink(peer.Id, cutOff.Id);
        }

        await kit.RunUntilAsync(() => peers.All(n => n.IsDissolved), Limit, "the other two commit and apply the Dissolve");
        await kit.RunUntilAsync(
            () => cutOff.GetStatus().SplitBootstrapIncarnations.SequenceEqual([FirstIncarnation]),
            Limit,
            "the cut-off member reports the split it can't decide");
        cutOff.IsRemoved.Should().BeFalse("its log holds a command it can't tell was never committed");

        // Its peers are gone for good, so it keeps reporting the split for an operator to resolve.
        foreach (var peer in peers)
        {
            kit.Hub.UnblockLink(cutOff.Id, peer.Id);
            kit.Hub.UnblockLink(peer.Id, cutOff.Id);
        }

        await kit.RunForAsync(StaleNodeTimeout * 2, TimeSpan.FromMilliseconds(200));
        cutOff.IsRemoved.Should().BeFalse();
        cutOff.GetStatus().SplitBootstrapIncarnations.Should().Equal([FirstIncarnation]);
        await kit.StopAsync(cutOff);
        var outcome = async () => await command;
        await outcome.Should().ThrowAsync<Exception>("the command never committed");
    }

    /// <summary>
    /// Starts the first cluster on {A, B, C} and the second on {D, E, F}, under the same cluster name.
    /// Each node's storage survives its disposal, so that a test can restart it.
    /// </summary>
    private static async Task<Dictionary<NodeId, GatedStorage>> StartBothAsync(NodeTestKit kit, int seed)
    {
        SecondIncarnation.Should().NotBe(FirstIncarnation);
        var storages = new Dictionary<NodeId, GatedStorage>();
        var i = 0;
        foreach (var configuration in new[] { First, Second })
        {
            foreach (var id in configuration.Voters)
            {
                storages[id] = new GatedStorage(keptOnDispose: true);
                await kit.StartAsync(id, configuration, storages[id], seed: (seed * 10) + i++, configure: b => b.WithTiming(RaftTimingOptions.Default with { StaleNodeTimeout = StaleNodeTimeout }));
            }
        }

        return storages;
    }

    private static async Task<List<LogEntry>> DissolveEntriesAsync(GatedStorage storage)
    {
        var state = await storage.LoadAsync(Ct);
        var entries = await storage.ReadAsync(state.FirstLogIndex, (int)(state.LastLogIndex - state.FirstLogIndex + 1), Ct);
        return [.. entries.Where(e => e.Kind == LogEntryKind.Dissolve)];
    }
}
