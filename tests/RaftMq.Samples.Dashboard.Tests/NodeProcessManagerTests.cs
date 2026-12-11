using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Tests;

public sealed class NodeProcessManagerTests : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    private readonly FakeLauncher _launcher = new();
    private readonly FakeControlClient _control = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly NodeProcessManager _manager;
    private int _nextPort = 6000;
    private int _changes;

    public NodeProcessManagerTests()
    {
        var settings = new DashboardSettings
        {
            Cluster = "test",
            RabbitMq = "amqp://u:p@broker:5672",
            NodeAssembly = "/nodes/RaftMq.Samples.Node.dll",
            StopTimeout = StopTimeout,
        };
        _manager = new NodeProcessManager(settings, _launcher, _control, _time, () => ++_nextPort);
        _manager.Changed += (_, _) => Interlocked.Increment(ref _changes);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _manager.DisposeAsync();

    [Fact]
    public void Start_cluster_spawns_three_nodes_with_their_own_ids_and_ports()
    {
        var nodes = _manager.StartCluster();

        nodes.Should().HaveCount(3);
        nodes.Select(static node => node.Name).Should().Equal("node-1", "node-2", "node-3");
        nodes.Select(static node => node.NodeId).Should().OnlyHaveUniqueItems();
        nodes.Select(static node => node.ControlUrl.ToString()).Should().Equal(
            "http://127.0.0.1:6001/", "http://127.0.0.1:6002/", "http://127.0.0.1:6003/");
        nodes.Should().AllSatisfy(static node => node.State.Should().Be(NodeProcessState.Running));
        _launcher.Processes.Should().HaveCount(3);
        for (var i = 0; i < 3; i++)
        {
            var process = _launcher.Processes[i];
            process.Argument("--cluster").Should().Be("test");
            process.Argument("--rabbitmq").Should().Be("amqp://u:p@broker:5672");
            process.Argument("--bootstrap").Should().Be("3");
            process.Argument("--node-id").Should().Be(nodes[i].NodeId.ToString());
            process.Argument("--port").Should().Be((6001 + i).ToString(System.Globalization.CultureInfo.InvariantCulture));
            process.Argument("--parent-pid").Should().Be(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            nodes[i].ProcessId.Should().Be(process.Id);
            process.Environment.Should().ContainKey("OTEL_SERVICE_NAME");
        }

        _changes.Should().Be(3);
    }

    [Fact]
    public void Start_cluster_is_refused_while_a_node_runs()
    {
        _manager.Spawn();

        var start = () => _manager.StartCluster();

        start.Should().Throw<InvalidOperationException>();
        _launcher.Processes.Should().HaveCount(1);
    }

    [Fact]
    public async Task Start_cluster_works_again_once_every_node_has_exited()
    {
        _manager.StartCluster();
        foreach (var node in _manager.Nodes)
        {
            _manager.Kill(node.Name);
            await _manager.WaitForExitAsync(node.Name, Ct);
        }

        _manager.StartCluster().Select(static node => node.Name).Should().Equal("node-4", "node-5", "node-6");
    }

    [Fact]
    public void Each_node_reports_telemetry_as_its_own_service()
    {
        var nodeId = NodeId.Parse("0123456789abcdef0123456789abcdef");

        var environment = NodeProcessManager.BuildEnvironment(nodeId);

        environment.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["OTEL_SERVICE_NAME"] = "node-01234567",
            ["OTEL_RESOURCE_ATTRIBUTES"] = "service.instance.id=0123456789abcdef0123456789abcdef",
        });
    }

    [Fact]
    public void Without_a_broker_setting_the_node_uses_its_own_default()
    {
        var arguments = NodeProcessManager.BuildArguments(
            new DashboardSettings { Cluster = "demo", NodeAssembly = "node.dll", StopTimeout = StopTimeout },
            NodeId.New(),
            5000,
            42);

        arguments.Should().NotContain("--rabbitmq");
        arguments.Should().ContainInConsecutiveOrder("--parent-pid", "42");
    }

    [Fact]
    public void A_failed_launch_tracks_no_node()
    {
        _launcher.Failure = new FileNotFoundException("no node assembly");

        var spawn = () => _manager.Spawn();

        spawn.Should().Throw<FileNotFoundException>();
        _manager.Nodes.Should().BeEmpty();
    }

    [Fact]
    public async Task Kill_kills_the_process_and_marks_the_node_killed()
    {
        var node = _manager.Spawn();

        _manager.Kill(node.Name);
        await _manager.WaitForExitAsync(node.Name, Ct);

        _launcher.Processes[0].KillCount.Should().Be(1);
        var killed = _manager.Nodes.Single();
        killed.State.Should().Be(NodeProcessState.Killed);
        killed.ExitCode.Should().Be(137);
        killed.ExitedAt.Should().Be(_time.GetUtcNow());
        killed.IsAlive.Should().BeFalse();
    }

    [Fact]
    public async Task Killing_an_exited_node_does_nothing()
    {
        var node = _manager.Spawn();
        _launcher.Processes[0].Exit(1);
        await _manager.WaitForExitAsync(node.Name, Ct);

        _manager.Kill(node.Name);

        _launcher.Processes[0].KillCount.Should().Be(0);
        _manager.Nodes.Single().State.Should().Be(NodeProcessState.Exited);
    }

    [Fact]
    public async Task A_process_that_exits_on_its_own_is_marked_exited_with_its_code()
    {
        var node = _manager.Spawn();

        _launcher.Processes[0].Exit(3);
        await _manager.WaitForExitAsync(node.Name, Ct);

        var exited = _manager.Nodes.Single();
        exited.State.Should().Be(NodeProcessState.Exited);
        exited.ExitCode.Should().Be(3);
    }

    [Fact]
    public async Task Stop_asks_the_node_to_leave_and_waits_for_it_to_exit()
    {
        var node = _manager.Spawn();

        var stop = _manager.StopAsync(node.Name, Ct);

        _control.Calls.Should().Equal((node.ControlUrl, "leave"));
        _manager.Nodes.Single().State.Should().Be(NodeProcessState.Stopping);
        stop.IsCompleted.Should().BeFalse();

        _launcher.Processes[0].Exit(0);
        await stop;

        var stopped = _manager.Nodes.Single();
        stopped.State.Should().Be(NodeProcessState.Exited);
        stopped.ExitCode.Should().Be(0);
        stopped.LastError.Should().BeNull();
        _launcher.Processes[0].KillCount.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_leave_keeps_the_node_running_and_says_why()
    {
        var node = _manager.Spawn();
        _control.Failure = new HttpRequestException("no leader", null, HttpStatusCode.ServiceUnavailable);

        await _manager.StopAsync(node.Name, Ct);

        var running = _manager.Nodes.Single();
        running.State.Should().Be(NodeProcessState.Running);
        running.LastError.Should().Contain("no leader");
        _launcher.Processes[0].KillCount.Should().Be(0);
    }

    [Fact]
    public async Task A_node_that_does_not_exit_after_leaving_is_killed_after_the_stop_timeout()
    {
        var node = _manager.Spawn();

        var stop = _manager.StopAsync(node.Name, Ct);
        _time.Advance(StopTimeout - TimeSpan.FromSeconds(1));
        stop.IsCompleted.Should().BeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));
        await stop;

        _launcher.Processes[0].KillCount.Should().Be(1);
        var killed = _manager.Nodes.Single();
        killed.State.Should().Be(NodeProcessState.Killed);
        killed.LastError.Should().Contain("did not exit");
    }

    [Fact]
    public async Task Stop_is_refused_while_the_node_is_already_stopping()
    {
        var node = _manager.Spawn();
        _control.Gate = new TaskCompletionSource();
        var first = _manager.StopAsync(node.Name, Ct);

        var second = () => _manager.StopAsync(node.Name, Ct);

        await second.Should().ThrowAsync<InvalidOperationException>();
        _control.Gate.SetResult();
        _launcher.Processes[0].Exit(0);
        await first;
    }

    [Fact]
    public async Task Kill_during_a_stop_ends_the_stop()
    {
        var node = _manager.Spawn();
        var stop = _manager.StopAsync(node.Name, Ct);

        _manager.Kill(node.Name);
        await stop;

        _manager.Nodes.Single().State.Should().Be(NodeProcessState.Killed);
    }

    [Fact]
    public async Task Pause_and_resume_call_the_control_endpoint_and_track_the_switch()
    {
        var node = _manager.Spawn();

        await _manager.SetNetworkPausedAsync(node.Name, paused: true, Ct);
        _manager.Nodes.Single().NetworkPaused.Should().BeTrue();

        await _manager.SetNetworkPausedAsync(node.Name, paused: false, Ct);
        _manager.Nodes.Single().NetworkPaused.Should().BeFalse();

        _control.Calls.Select(static call => call.Action).Should().Equal("pause", "resume");
        _control.Calls.Should().AllSatisfy(call => call.Url.Should().Be(node.ControlUrl));
    }

    [Fact]
    public async Task A_failed_pause_leaves_the_switch_unchanged_and_says_why()
    {
        var node = _manager.Spawn();
        _control.Failure = new HttpRequestException("connection refused");

        await _manager.SetNetworkPausedAsync(node.Name, paused: true, Ct);

        var info = _manager.Nodes.Single();
        info.NetworkPaused.Should().BeFalse();
        info.LastError.Should().Be("Pause failed: connection refused");
    }

    [Fact]
    public async Task Pause_is_refused_for_an_exited_node()
    {
        var node = _manager.Spawn();
        _manager.Kill(node.Name);
        await _manager.WaitForExitAsync(node.Name, Ct);

        var pause = () => _manager.SetNetworkPausedAsync(node.Name, paused: true, Ct);

        await pause.Should().ThrowAsync<InvalidOperationException>();
        _control.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_paused_node_that_exits_no_longer_shows_as_paused()
    {
        var node = _manager.Spawn();
        await _manager.SetNetworkPausedAsync(node.Name, paused: true, Ct);

        _manager.Kill(node.Name);
        await _manager.WaitForExitAsync(node.Name, Ct);

        _manager.Nodes.Single().NetworkPaused.Should().BeFalse();
    }

    [Fact]
    public void An_unknown_node_name_is_refused()
    {
        var kill = () => _manager.Kill("node-9");

        kill.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Output_keeps_the_last_lines()
    {
        _manager.Spawn();
        var process = _launcher.Processes[0];

        for (var i = 1; i <= NodeProcessManager.OutputLines + 5; i++)
        {
            process.Write("line " + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var output = _manager.Nodes.Single().RecentOutput;
        output.Should().HaveCount(NodeProcessManager.OutputLines);
        output[0].Should().Be("line 6");
        output[^1].Should().Be("line 205");
    }

    [Fact]
    public async Task Clear_exited_removes_only_exited_nodes_and_disposes_their_processes()
    {
        var nodes = _manager.StartCluster();
        _manager.Kill(nodes[1].Name);
        await _manager.WaitForExitAsync(nodes[1].Name, Ct);

        _manager.ClearExited();

        _manager.Nodes.Select(static node => node.Name).Should().Equal("node-1", "node-3");
        _launcher.Processes[1].Disposed.Should().BeTrue();
        _launcher.Processes[0].Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task Stopping_the_dashboard_kills_every_running_node()
    {
        _manager.StartCluster();
        _launcher.Processes[0].Exit(0);
        await _manager.WaitForExitAsync("node-1", Ct);

        await ((IHostedService)_manager).StopAsync(Ct);

        _launcher.Processes[0].KillCount.Should().Be(0);
        _launcher.Processes.Skip(1).Should().AllSatisfy(static process => process.KillCount.Should().Be(1));
        _manager.Nodes.Should().AllSatisfy(static node => node.IsAlive.Should().BeFalse());
    }

    [Fact]
    public async Task Shutdown_does_not_hang_on_a_process_that_is_slow_to_die()
    {
        _manager.Spawn();
        _launcher.Processes[0].ExitsOnKill = false;

        var stop = ((IHostedService)_manager).StopAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(10));
        await stop;

        _launcher.Processes[0].KillCount.Should().Be(1);
        _launcher.Processes[0].Exit(137);
    }
}
