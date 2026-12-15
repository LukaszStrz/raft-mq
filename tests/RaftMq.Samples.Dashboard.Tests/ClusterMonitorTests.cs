using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Discovery;
using RaftMq.Hosting;
using RaftMq.Samples.Dashboard.Monitoring;
using RaftMq.Samples.Dashboard.Processes;
using RaftMq.Samples.Node;
using RaftMq.Transport.InMemory;

namespace RaftMq.Samples.Dashboard.Tests;

/// <summary>
/// The live view against real sample nodes in this process, over an <see cref="InMemoryTransportHub"/>:
/// the monitor finds them through its passive observer (their announced control URLs) and polls them
/// over HTTP, as it does with node processes on RabbitMQ.
/// </summary>
public sealed class ClusterMonitorTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryTransportHub _hub = new();
    private readonly string _cluster = "dashboard-" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<WebApplication> _nodes = [];
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private NodeProcessManager _manager = null!;
    private ClusterMonitor _monitor = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var settings = new DashboardSettings
        {
            Cluster = _cluster,
            NodeAssembly = "unused.dll",
            StopTimeout = TimeSpan.FromSeconds(5),
            PollInterval = TimeSpan.FromMilliseconds(100),
        };
        var control = new HttpNodeControlClient(_http);
        _manager = new NodeProcessManager(settings, new FakeLauncher(), control, TimeProvider.System);
        _monitor = new ClusterMonitor(
            settings,
            _manager,
            control,
            ct => DiscoveryObserver.StartAsync(_cluster, new InMemoryTransport(_hub), cancellationToken: ct),
            TimeProvider.System,
            NullLogger<ClusterMonitor>.Instance);
        await _monitor.StartAsync(Ct);

        // The observer listens before the nodes start, so it receives their Announce with the control URL.
        await EventuallyAsync(() => _monitor.ObserverConnected);
        for (var i = 0; i < 3; i++)
        {
            _nodes.Add(NodeApp.Build(
                ["--cluster", _cluster, "--bootstrap", "3", "--leave-on-shutdown", "false", "--Logging:LogLevel:Default", "None"],
                _ => new InMemoryTransport(_hub),
                FastTiming));
        }

        await Task.WhenAll(_nodes.Select(static node => node.StartAsync(Ct)));
    }

    public async ValueTask DisposeAsync()
    {
        await _monitor.StopAsync(CancellationToken.None);
        _monitor.Dispose();
        foreach (var node in _nodes.ToList())
        {
            await StopAsync(node);
        }

        await _manager.DisposeAsync();
        _http.Dispose();
    }

    [Fact]
    public async Task Shows_the_cluster_its_writes_and_a_new_election_after_the_leader_dies()
    {
        // Every node's status names the leader, so a follower can forward a write to it.
        var view = await WaitForViewAsync(static view =>
            view.LeaderId is { } leader
            && view.Nodes.Count(static row => row.Member == MemberState.Voter) == 3
            && view.Nodes.All(row => row.LeaderId == leader && row.CommitIndex is not null));
        view.Nodes.Should().AllSatisfy(row => row.Process.Should().BeNull("the nodes were not started by the dashboard"));
        view.Nodes.Should().ContainSingle(static row => row.Role == "Leader");
        view.Events.Should().Contain(static e => e.Kind == ClusterEventKind.Election);
        view.Timeline.Should().NotBeEmpty();

        // A write through a follower is forwarded to the leader and shows up on every node.
        var follower = view.Nodes.First(static row => row.Role == "Follower");
        var previous = await _monitor.WriteAsync(follower.Id, "color", "blue", Ct);
        previous.Should().BeNull();
        view = await WaitForViewAsync(static view =>
            view.Keys.Contains("color") && view.Nodes.All(static row => row.Items?.GetValueOrDefault("color") == "blue"));

        // Each node's own log holds the write, decoded, and applied.
        foreach (var row in view.Nodes)
        {
            var log = await _monitor.ReadLogAsync(row.Id, from: null, limit: 50, Ct);
            log.Id.Should().Be(row.Id.ToString());
            var write = log.Entries.Should().ContainSingle(static e => e.Operation == "set").Subject;
            write.Should().BeEquivalentTo(new { Key = "color", Value = "blue", Kind = "Command" });
            LogPageFormat.State(log, write).Should().Be(LogEntryState.Applied);
        }

        // The leader dies: the view shows it silent, then the other two elect a new leader.
        var oldLeader = view.LeaderId!.Value;
        var oldTerm = view.Term;
        await StopAsync(_nodes.Single(node => node.Services.GetRequiredService<IRaftNode>().Id == oldLeader));
        view = await WaitForViewAsync(view =>
            view.LeaderId is { } leader && leader != oldLeader && view.Term > oldTerm
            && view.Nodes.Single(row => row.Id == oldLeader).Member == MemberState.Stale);
        view.Events.Should().Contain(e =>
            e.Kind == ClusterEventKind.Election && e.Text == $"{view.LeaderName} elected leader in term {view.Term}");
        var silent = oldLeader.ToString()[..8] + " went silent";
        view.Events.Should().Contain(e => e.Kind == ClusterEventKind.Liveness && e.Text.StartsWith(silent, StringComparison.Ordinal));
    }

    private async Task<ClusterView> WaitForViewAsync(Func<ClusterView, bool> condition)
    {
        await EventuallyAsync(() => condition(_monitor.View));
        return _monitor.View;
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(WaitTimeout);
        while (!condition())
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task StopAsync(WebApplication node)
    {
        if (!_nodes.Remove(node))
        {
            return;
        }

        try
        {
            await node.StopAsync(CancellationToken.None);
        }
        finally
        {
            await node.DisposeAsync();
        }
    }

    private static void FastTiming(RaftMqOptions options)
    {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(30);
        options.ElectionTimeoutMin = TimeSpan.FromMilliseconds(200);
        options.ElectionTimeoutMax = TimeSpan.FromMilliseconds(400);
        options.DiscoveryHeartbeatInterval = TimeSpan.FromMilliseconds(100);

        // Long enough that the dead leader stays a (stale) voter while the test looks at it.
        options.StaleNodeTimeout = TimeSpan.FromSeconds(30);
        options.LeaveTimeout = TimeSpan.FromSeconds(5);
        options.BootstrapTimeout = TimeSpan.FromSeconds(10);
    }
}
