using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;

namespace RaftMq.IntegrationTests;

/// <summary>
/// What a hosted node does across a host stop and a new start: whether it leaves the cluster, and
/// which id it resumes under.
/// </summary>
public sealed class HostedRestartTests : IAsyncLifetime
{
    private readonly HostedCluster _cluster = new();
    private readonly List<string> _directories = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        // A node holds its directory's lock file until its host is disposed.
        await _cluster.DisposeAsync();
        foreach (var directory in _directories)
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_node_on_file_storage_stays_a_member_on_shutdown_and_resumes_under_its_stored_id()
    {
        await _cluster.StartClusterAsync(3, SlowStaleness);
        var directory = NewDirectory();
        var first = await _cluster.StartAsync(SlowStaleness, raft => raft.UseFileStorage(directory));
        var id = first.Node.Id;
        await HostedCluster.WaitUntilAsync(() => LeaderOf(_cluster)?.Node.Configuration.IsVoter(id) == true, "the file storage node to become a voter");

        await first.StopAsync();
        await first.DisposeAsync();

        var leader = await WaitForLeaderAsync();
        leader.Node.Configuration.IsVoter(id).Should().BeTrue("a node on durable storage does not leave by default");
        await leader.Node.ProposeAsync(HostedCluster.Set("while", "down"), TestContext.Current.CancellationToken);

        var second = await _cluster.StartAsync(SlowStaleness, raft => raft.UseFileStorage(directory));

        second.Node.Id.Should().Be(id, "the host stored the id it chose on the first start");
        await HostedCluster.WaitUntilAsync(() => second.State.TryGetValue("while", out _), "the restarted node to catch up");
    }

    [Fact]
    public async Task A_replacement_id_is_stored_so_a_restart_resumes_as_the_replacement()
    {
        await _cluster.StartClusterAsync(3, SlowStaleness);
        var directory = NewDirectory();
        var configured = NodeId.New();
        void Configure(Hosting.RaftMqOptions options)
        {
            SlowStaleness(options);
            options.NodeId = configured;
        }

        var first = await _cluster.StartAsync(Configure, raft => raft.UseFileStorage(directory));
        await HostedCluster.WaitUntilAsync(() => LeaderOf(_cluster)?.Node.Configuration.IsVoter(configured) == true, "the file storage node to become a voter");

        await RemoveAsync(configured);
        await HostedCluster.WaitUntilAsync(
            () => first.Node.Id != configured && LeaderOf(_cluster)?.Node.Configuration.IsVoter(first.Node.Id) == true,
            "the host to start a replacement that becomes a voter");
        var replacement = first.Node.Id;
        await first.StopAsync();
        await first.DisposeAsync();

        var second = await _cluster.StartAsync(Configure, raft => raft.UseFileStorage(directory));

        second.Node.Id.Should().Be(replacement, "the stored replacement id wins over the configured id the cluster removed");
        await (await WaitForLeaderAsync()).Node.ProposeAsync(HostedCluster.Set("after", "restart"), TestContext.Current.CancellationToken);
        await HostedCluster.WaitUntilAsync(() => second.State.TryGetValue("after", out _), "the restarted replacement to apply a command");
        (await WaitForLeaderAsync()).Node.Configuration.IsVoter(replacement).Should().BeTrue();
    }

    [Fact]
    public async Task A_restart_after_a_crash_between_the_wipe_and_storing_the_replacement_id_still_ends_under_a_new_id()
    {
        await _cluster.StartClusterAsync(3, SlowStaleness);
        var directory = NewDirectory();
        var removed = NodeId.New();
        var first = await _cluster.StartAsync(
            options =>
            {
                SlowStaleness(options);
                options.NodeId = removed;
            },
            raft => raft.UseFileStorage(directory));
        await HostedCluster.WaitUntilAsync(() => LeaderOf(_cluster)?.Node.Configuration.IsVoter(removed) == true, "the file storage node to become a voter");
        await RemoveAsync(removed);
        await HostedCluster.WaitUntilAsync(() => first.Node.Id != removed, "the host to start a replacement");
        await first.StopAsync();
        await first.DisposeAsync();

        // What a crash right after the wipe leaves: empty storage, and the removed id still stored.
        Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "node-id"), removed.ToString(), TestContext.Current.CancellationToken);

        var second = await _cluster.StartAsync(SlowStaleness, raft => raft.UseFileStorage(directory));

        await HostedCluster.WaitUntilAsync(
            () => second.Node.Id != removed && LeaderOf(_cluster)?.Node.Configuration.IsVoter(second.Node.Id) == true,
            "the cluster to turn the removed id away and the host to start a new node that joins");
        var stored = await File.ReadAllTextAsync(Path.Combine(directory, "node-id"), TestContext.Current.CancellationToken);
        stored.Should().Be(second.Node.Id.ToString());
    }

    [Fact]
    public async Task A_new_id_is_not_given_to_file_storage_that_holds_state_without_a_stored_id()
    {
        var directory = NewDirectory();
        var first = await _cluster.StartAsync(options => options.Bootstrap = BootstrapMode.Single, raft => raft.UseFileStorage(directory));
        await HostedCluster.WaitUntilAsync(() => first.Node.IsLeader, "the single node to lead");
        await first.DisposeAsync();
        File.Delete(Path.Combine(directory, "node-id"));

        var second = _cluster.Create(options => options.Bootstrap = BootstrapMode.Single, raft => raft.UseFileStorage(directory));
        var start = () => second.Host.StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*earlier node*");
        File.Exists(Path.Combine(directory, "node-id")).Should().BeFalse("no id is stored for state that belongs to an unknown node");
    }

    [Fact]
    public async Task The_only_voter_stops_without_trying_to_leave()
    {
        var node = await _cluster.StartAsync(
            options => options.Bootstrap = BootstrapMode.Single,
            raft => raft.Services.AddFakeLogging());
        await HostedCluster.WaitUntilAsync(() => node.Node.IsLeader, "the single node to lead");
        var logs = node.Host.Services.GetRequiredService<FakeLogCollector>();

        await node.StopAsync();

        logs.GetSnapshot()
            .Where(record => record.Id.Id is 5002 or 5003)
            .Should().BeEmpty("a sole voter has no one to hand the cluster to, so the host does not try");
    }

    [Fact]
    public async Task LeaveOnShutdown_makes_a_node_on_file_storage_leave()
    {
        await _cluster.StartClusterAsync(3, SlowStaleness);
        var directory = NewDirectory();
        var node = await _cluster.StartAsync(
            options =>
            {
                SlowStaleness(options);
                options.LeaveOnShutdown = true;
            },
            raft => raft.UseFileStorage(directory));
        var id = node.Node.Id;
        await HostedCluster.WaitUntilAsync(() => LeaderOf(_cluster)?.Node.Configuration.IsVoter(id) == true, "the file storage node to become a voter");

        await node.StopAsync();

        (await WaitForLeaderAsync()).Node.Configuration.IsTombstoned(id).Should().BeTrue();
    }

    /// <summary>
    /// Keeps a stopped member in the cluster for longer than a restart takes.
    /// </summary>
    private static void SlowStaleness(Hosting.RaftMqOptions options) => options.StaleNodeTimeout = TimeSpan.FromSeconds(60);

    private static HostedNode? LeaderOf(HostedCluster cluster) => HostedCluster.Leader(cluster.Nodes);

    /// <summary>
    /// Removes <paramref name="node"/>, trying again while the leader still commits the change that
    /// made it a voter (a configuration takes effect when appended, before it commits).
    /// </summary>
    private async Task RemoveAsync(NodeId node)
    {
        var deadline = DateTime.UtcNow + HostedCluster.WaitTimeout;
        while (true)
        {
            try
            {
                await (await WaitForLeaderAsync()).Node.RemoveMemberAsync(node, TestContext.Current.CancellationToken);
                return;
            }
            catch (Exception ex) when (ex is MembershipChangeInProgressException or NotLeaderException && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }
    }

    private async Task<HostedNode> WaitForLeaderAsync()
    {
        await HostedCluster.WaitUntilAsync(() => LeaderOf(_cluster) is not null, "every running node to follow one leader");
        return LeaderOf(_cluster)!;
    }

    private string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "raftmq-it-" + Guid.NewGuid().ToString("N"));
        _directories.Add(directory);
        return directory;
    }
}
