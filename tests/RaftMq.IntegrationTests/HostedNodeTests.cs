using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace RaftMq.IntegrationTests;

public sealed class HostedNodeTests : IAsyncLifetime
{
    private readonly HostedCluster _cluster = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _cluster.DisposeAsync();

    [Fact]
    public async Task Single_bootstrap_node_leads_and_applies_commands()
    {
        var node = await _cluster.StartAsync(options => options.Bootstrap = BootstrapMode.Single);

        await HostedCluster.WaitUntilAsync(() => node.Node.IsLeader, "the single node to lead");
        await node.Node.ProposeAsync(HostedCluster.Set("a", "1"), TestContext.Current.CancellationToken);

        node.State.TryGetValue("a", out var value).Should().BeTrue();
        Encoding.UTF8.GetString(value.Span).Should().Be("1");
    }

    [Fact]
    public async Task Nodes_started_together_form_the_expected_initial_set()
    {
        var nodes = await _cluster.StartClusterAsync(3);

        var leader = HostedCluster.Leader(nodes)!;
        leader.Node.Configuration.Voters.Should().BeEquivalentTo(nodes.Select(node => node.Node.Id));
        await nodes[0].Node.ProposeAsync(HostedCluster.Set("k", "v"), TestContext.Current.CancellationToken);
        await HostedCluster.WaitUntilAsync(() => nodes.All(node => node.State.Count == 1), "every node to apply the command");
    }

    [Fact]
    public async Task A_node_started_later_joins_and_becomes_a_voter()
    {
        var nodes = await _cluster.StartClusterAsync(3);

        var joiner = await _cluster.StartAsync();

        await HostedCluster.WaitUntilAsync(
            () => HostedCluster.Leader(_cluster.Nodes) is { } leader && leader.Node.Configuration.IsVoter(joiner.Node.Id),
            "the joiner to become a voter");
        await nodes[0].Node.ProposeAsync(HostedCluster.Set("after", "join"), TestContext.Current.CancellationToken);
        await HostedCluster.WaitUntilAsync(() => joiner.State.TryGetValue("after", out _), "the joiner to apply a command");
    }

    [Fact]
    public async Task Stopping_a_follower_host_leaves_the_cluster()
    {
        var nodes = await _cluster.StartClusterAsync(3);
        var leader = HostedCluster.Leader(nodes)!;
        var follower = nodes.First(node => node != leader);
        var id = follower.Node.Id;

        await follower.StopAsync();

        var configuration = leader.Node.Configuration;
        configuration.IsMember(id).Should().BeFalse();
        configuration.IsTombstoned(id).Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_the_leader_host_hands_leadership_over_and_leaves()
    {
        var nodes = await _cluster.StartClusterAsync(3);
        var leader = HostedCluster.Leader(nodes)!;
        var id = leader.Node.Id;
        var rest = nodes.Where(node => node != leader).ToList();

        await leader.StopAsync();

        await HostedCluster.WaitUntilAsync(
            () => HostedCluster.Leader(rest) is { } next && !next.Node.Configuration.IsMember(id),
            "a remaining node to lead without the old leader");
        var next = HostedCluster.Leader(rest)!;
        next.Node.Configuration.IsTombstoned(id).Should().BeTrue();
        await rest[0].Node.ProposeAsync(HostedCluster.Set("after", "leader left"), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_node_far_behind_catches_up_through_a_snapshot()
    {
        static void SmallSnapshots(Hosting.RaftMqOptions options)
        {
            options.SnapshotThresholdEntries = 5;
            options.SnapshotChunkBytes = 64;
        }

        var nodes = await _cluster.StartClusterAsync(3, SmallSnapshots);
        for (var i = 0; i < 30; i++)
        {
            await nodes[0].Node.ProposeAsync(HostedCluster.Set($"key{i}", $"value{i}"), TestContext.Current.CancellationToken);
        }

        await HostedCluster.WaitUntilAsync(
            () => nodes.All(node => node.State.Count == 30),
            "every node to apply the commands");

        var joiner = await _cluster.StartAsync(SmallSnapshots);

        await HostedCluster.WaitUntilAsync(() => joiner.State.Count == 30, "the joiner to receive the state");
        joiner.State.Items.Select(item => (item.Key, Encoding.UTF8.GetString(item.Value.Span)))
            .Should().Equal(nodes[0].State.Items.Select(item => (item.Key, Encoding.UTF8.GetString(item.Value.Span))));
    }

    [Fact]
    public async Task A_removed_node_is_replaced_by_a_new_node_with_a_new_id()
    {
        var nodes = await _cluster.StartClusterAsync(3);
        var leader = HostedCluster.Leader(nodes)!;
        var victim = nodes.First(node => node != leader);
        var oldId = victim.Node.Id;
        var oldState = victim.State;
        await leader.Node.ProposeAsync(HostedCluster.Set("before", "removal"), TestContext.Current.CancellationToken);

        await leader.Node.RemoveMemberAsync(oldId, TestContext.Current.CancellationToken);

        await HostedCluster.WaitUntilAsync(
            () => victim.Node.Id != oldId && leader.Node.Configuration.IsVoter(victim.Node.Id),
            "the host to start a new node that joins as a voter");
        leader.Node.Configuration.IsTombstoned(oldId).Should().BeTrue();
        victim.State.Should().NotBeSameAs(oldState, "a new node starts with a new state machine");
        await HostedCluster.WaitUntilAsync(() => victim.State.TryGetValue("before", out _), "the new node to rebuild the state");
    }

    [Fact]
    public async Task Events_of_a_replacement_node_reach_handlers_on_the_hosted_node()
    {
        var nodes = await _cluster.StartClusterAsync(3);
        var leader = HostedCluster.Leader(nodes)!;
        var victim = nodes.First(node => node != leader);
        var oldId = victim.Node.Id;
        var roles = new List<RaftRole>();
        victim.Node.RoleChanged += (sender, e) =>
        {
            sender.Should().BeSameAs(victim.Node);
            lock (roles)
            {
                roles.Add(e.Role);
            }
        };

        await leader.Node.RemoveMemberAsync(oldId, TestContext.Current.CancellationToken);

        await HostedCluster.WaitUntilAsync(() => victim.Node.Id != oldId && victim.Node.Role == RaftRole.Follower, "the new node to become a voter");
        await HostedCluster.WaitUntilAsync(
            () =>
            {
                lock (roles)
                {
                    return roles.Contains(RaftRole.Follower);
                }
            },
            "the new node's role change to be raised");
    }

    [Fact]
    public async Task A_node_on_file_storage_resumes_after_a_restart_without_leaving()
    {
        var directory = Path.Combine(Path.GetTempPath(), "raftmq-it-" + Guid.NewGuid().ToString("N"));
        var id = NodeId.New();
        try
        {
            void Configure(Hosting.RaftMqOptions options)
            {
                options.Bootstrap = BootstrapMode.Single;
                options.NodeId = id;
                options.LeaveOnShutdown = false;
            }

            var first = await _cluster.StartAsync(Configure, raft => raft.UseFileStorage(directory));
            await HostedCluster.WaitUntilAsync(() => first.Node.IsLeader, "the node to lead");
            await first.Node.ProposeAsync(HostedCluster.Set("durable", "yes"), TestContext.Current.CancellationToken);
            await first.DisposeAsync();

            var second = await _cluster.StartAsync(Configure, raft => raft.UseFileStorage(directory));

            second.Node.Id.Should().Be(id);
            await HostedCluster.WaitUntilAsync(() => second.State.TryGetValue("durable", out _), "the restarted node to apply its log again");

            // The node holds the directory's lock file until its host is disposed.
            await second.DisposeAsync();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
