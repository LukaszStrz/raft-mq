using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Discovery;
using RaftMq.Samples.Dashboard.Monitoring;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Tests;

/// <summary>One monitor round over fake node processes and a fake control client.</summary>
public sealed class ClusterMonitorRoundTests : IAsyncDisposable
{
    private readonly FakeControlClient _control = new();
    private readonly NodeProcessManager _manager;
    private readonly ClusterMonitor _monitor;
    private int _nextPort = 7000;

    public ClusterMonitorRoundTests()
    {
        var settings = new DashboardSettings { Cluster = "test", NodeAssembly = "unused.dll", StopTimeout = TimeSpan.FromSeconds(5) };
        _manager = new NodeProcessManager(settings, new FakeLauncher(), _control, TimeProvider.System, () => ++_nextPort);
        _monitor = new ClusterMonitor(
            settings,
            _manager,
            _control,
            static _ => Task.FromException<DiscoveryObserver>(new InvalidOperationException("no broker in this test")),
            TimeProvider.System,
            NullLogger<ClusterMonitor>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        _monitor.Dispose();
        await _manager.DisposeAsync();
    }

    [Fact]
    public async Task A_node_that_answers_garbage_fails_only_its_own_row()
    {
        var good = _manager.Spawn();
        var bad = _manager.Spawn();
        _control.Statuses[good.ControlUrl] = new NodeStatusReport(
            good.NodeId.ToString(), "Leader", 1, good.NodeId.ToString(), [good.NodeId.ToString()], [], 1, 1, 1, false, [], false);
        _control.StatusFailures[bad.ControlUrl] = new NotSupportedException("The content type text/html is not supported.");

        await _monitor.PollOnceAsync(TestContext.Current.CancellationToken);

        var view = _monitor.View;
        view.LeaderId.Should().Be(good.NodeId);
        view.Nodes.Single(row => row.Id == good.NodeId).PollError.Should().BeNull();
        view.Nodes.Single(row => row.Id == bad.NodeId).PollError.Should().Be("The content type text/html is not supported.");
    }
}
