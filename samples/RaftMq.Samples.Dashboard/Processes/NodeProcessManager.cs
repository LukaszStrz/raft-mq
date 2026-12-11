using System.Globalization;
using System.Net.Sockets;

namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>
/// Starts and tracks the dashboard's node processes: start a cluster, spawn one more node, graceful
/// stop, kill, and pause/resume a node's network. Each node gets a new id, a free control port, the
/// dashboard's cluster and broker, and <c>--parent-pid</c> so it exits with the dashboard even when the
/// dashboard crashes. When the dashboard stops, this host service kills every node still running.
/// </summary>
internal sealed class NodeProcessManager : IHostedService, IAsyncDisposable
{
    /// <summary>The number of output lines kept per node.</summary>
    public const int OutputLines = 200;

    /// <summary>How long shutdown waits for killed processes to exit.</summary>
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly List<ManagedNode> _nodes = [];
    private readonly DashboardSettings _settings;
    private readonly INodeProcessLauncher _launcher;
    private readonly INodeControlClient _control;
    private readonly TimeProvider _time;
    private readonly Func<int> _freePort;
    private int _spawned;

    public NodeProcessManager(
        DashboardSettings settings,
        INodeProcessLauncher launcher,
        INodeControlClient control,
        TimeProvider time,
        Func<int>? freePort = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(time);
        _settings = settings;
        _launcher = launcher;
        _control = control;
        _time = time;
        _freePort = freePort ?? FreePort;
    }

    /// <summary>Raised, from any thread, when a node is added, removed or changes state.</summary>
    public event EventHandler? Changed;

    public string Cluster => _settings.Cluster;

    /// <summary>Every node this manager started and has not cleared yet, in start order.</summary>
    public IReadOnlyList<NodeProcessInfo> Nodes
    {
        get
        {
            lock (_lock)
            {
                return [.. _nodes.Select(static node => node.Snapshot())];
            }
        }
    }

    /// <summary>Whether any node process still runs; "Start cluster" is only for an empty dashboard.</summary>
    public bool AnyAlive
    {
        get
        {
            lock (_lock)
            {
                return _nodes.Any(static node => node.IsAlive);
            }
        }
    }

    /// <summary>
    /// Spawns the <see cref="DashboardSettings.InitialClusterSize"/> nodes that
    /// <c>ExpectInitialMembers(3)</c> waits for. Throws when a node of this dashboard still runs.
    /// </summary>
    public IReadOnlyList<NodeProcessInfo> StartCluster()
    {
        if (AnyAlive)
        {
            throw new InvalidOperationException("Nodes are still running. Stop or kill them before starting a new cluster.");
        }

        return [.. Enumerable.Range(0, DashboardSettings.InitialClusterSize).Select(_ => Spawn())];
    }

    /// <summary>
    /// Spawns one node. Started next to a running cluster, it joins it as a learner and is then
    /// promoted; started alone, it waits for the other initial members.
    /// </summary>
    public NodeProcessInfo Spawn()
    {
        var nodeId = NodeId.New();
        var port = _freePort();
        var controlUrl = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/"));
        var name = string.Create(CultureInfo.InvariantCulture, $"node-{Interlocked.Increment(ref _spawned)}");

        var output = new OutputBuffer();
        var process = _launcher.Launch(BuildArguments(_settings, nodeId, port, Environment.ProcessId), BuildEnvironment(nodeId), output.Add);
        var node = new ManagedNode(name, nodeId, controlUrl, process, output, _time.GetUtcNow());
        NodeProcessInfo snapshot;
        lock (_lock)
        {
            _nodes.Add(node);
            snapshot = node.Snapshot();
        }

        _ = WatchExitAsync(node);
        OnChanged();
        return snapshot;
    }

    /// <summary>
    /// Graceful stop: asks the node to leave the cluster, after which it exits on its own. If the leave
    /// fails, the node keeps running and <see cref="NodeProcessInfo.LastError"/> says why. If the node
    /// has not exited <see cref="DashboardSettings.StopTimeout"/> after leaving, it is killed.
    /// </summary>
    public async Task StopAsync(string name, CancellationToken ct)
    {
        var node = Find(name);
        lock (_lock)
        {
            if (node.State != NodeProcessState.Running)
            {
                throw new InvalidOperationException($"{name} is {node.State}, not running.");
            }

            node.State = NodeProcessState.Stopping;
            node.LastError = null;
        }

        OnChanged();
        try
        {
            await _control.LeaveAsync(node.ControlUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (node.State == NodeProcessState.Stopping)
                {
                    node.State = NodeProcessState.Running;
                }

                node.LastError = "Leave failed: " + ex.Message;
            }

            OnChanged();
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(_settings.StopTimeout, _time, timeout.Token);
        if (await Task.WhenAny(node.Settled, delay).ConfigureAwait(false) == node.Settled)
        {
            await timeout.CancelAsync().ConfigureAwait(false);
            return;
        }

        ct.ThrowIfCancellationRequested();
        lock (_lock)
        {
            node.LastError = string.Create(
                CultureInfo.InvariantCulture,
                $"Left the cluster but did not exit within {_settings.StopTimeout.TotalSeconds:0.#} s, so it was killed.");
        }

        Kill(node);
        await node.Settled.ConfigureAwait(false);
    }

    /// <summary>Kills the node's process at once, as a crash would. The cluster sees it go silent.</summary>
    public void Kill(string name) => Kill(Find(name));

    /// <summary>Pauses or resumes the node's network (its chaos switch); the process keeps running.</summary>
    public async Task SetNetworkPausedAsync(string name, bool paused, CancellationToken ct)
    {
        var node = Find(name);
        lock (_lock)
        {
            if (!node.IsAlive)
            {
                throw new InvalidOperationException($"{name} is {node.State}.");
            }
        }

        try
        {
            await _control.SetNetworkPausedAsync(node.ControlUrl, paused, ct).ConfigureAwait(false);
            lock (_lock)
            {
                node.NetworkPaused = paused;
                node.LastError = null;
            }
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            lock (_lock)
            {
                node.LastError = (paused ? "Pause failed: " : "Resume failed: ") + ex.Message;
            }
        }

        OnChanged();
    }

    /// <summary>Removes the nodes whose process has exited from the list.</summary>
    public void ClearExited()
    {
        List<ManagedNode> removed;
        lock (_lock)
        {
            removed = [.. _nodes.Where(static node => !node.IsAlive)];
            _nodes.RemoveAll(static node => !node.IsAlive);
        }

        foreach (var node in removed)
        {
            node.Process.Dispose();
        }

        if (removed.Count > 0)
        {
            OnChanged();
        }
    }

    /// <summary>Waits until the named node's process has exited and its state is updated.</summary>
    public Task WaitForExitAsync(string name, CancellationToken ct) => Find(name).Settled.WaitAsync(ct);

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Kills every node still running when the dashboard stops, so none is left behind.</summary>
    async Task IHostedService.StopAsync(CancellationToken cancellationToken) => await KillAllAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        await KillAllAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var node in _nodes)
            {
                node.Process.Dispose();
            }
        }
    }

    /// <summary>The node's command line, after the assembly path.</summary>
    internal static IReadOnlyList<string> BuildArguments(DashboardSettings settings, NodeId nodeId, int port, int parentProcessId)
    {
        List<string> arguments =
        [
            "--cluster", settings.Cluster,
            "--node-id", nodeId.ToString(),
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--bootstrap", DashboardSettings.InitialClusterSize.ToString(CultureInfo.InvariantCulture),
            "--parent-pid", parentProcessId.ToString(CultureInfo.InvariantCulture),
        ];
        if (settings.RabbitMq is { } rabbitMq)
        {
            arguments.AddRange(["--rabbitmq", rabbitMq]);
        }

        return arguments;
    }

    /// <summary>
    /// The environment variables the node gets on top of the dashboard's own: its OpenTelemetry service
    /// name (<c>node-</c> and the first 8 characters of its id) and instance id, so that under Aspire each
    /// node shows up as its own service instead of as another instance of the dashboard. Without an OTLP
    /// endpoint the node exports nothing, so they change nothing.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> BuildEnvironment(NodeId nodeId)
    {
        var id = nodeId.ToString();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OTEL_SERVICE_NAME"] = string.Concat("node-", id.AsSpan(0, 8)),
            ["OTEL_RESOURCE_ATTRIBUTES"] = "service.instance.id=" + id,
        };
    }

    private async Task KillAllAsync(CancellationToken ct)
    {
        List<ManagedNode> alive;
        lock (_lock)
        {
            alive = [.. _nodes.Where(static node => node.IsAlive)];
        }

        foreach (var node in alive)
        {
            Kill(node);
        }

        try
        {
            await Task.WhenAll(alive.Select(static node => node.Settled)).WaitAsync(ShutdownTimeout, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Killed processes that have not exited yet are gone soon; there is nothing more to do.
        }
    }

    private void Kill(ManagedNode node)
    {
        lock (_lock)
        {
            if (!node.IsAlive)
            {
                return;
            }

            node.KillRequested = true;
        }

        node.Process.Kill();
    }

    private async Task WatchExitAsync(ManagedNode node)
    {
        var exitCode = await node.Process.Exited.ConfigureAwait(false);
        lock (_lock)
        {
            node.State = node.KillRequested ? NodeProcessState.Killed : NodeProcessState.Exited;
            node.ExitCode = exitCode;
            node.ExitedAt = _time.GetUtcNow();
            node.NetworkPaused = false;
        }

        node.MarkSettled();
        OnChanged();
    }

    private ManagedNode Find(string name)
    {
        lock (_lock)
        {
            return _nodes.Find(node => node.Name == name)
                ?? throw new InvalidOperationException($"There is no node named {name}.");
        }
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>One node process; mutable fields are guarded by the manager's lock.</summary>
    private sealed class ManagedNode(
        string name,
        NodeId nodeId,
        Uri controlUrl,
        INodeProcess process,
        OutputBuffer output,
        DateTimeOffset startedAt)
    {
        private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name { get; } = name;

        public Uri ControlUrl { get; } = controlUrl;

        public INodeProcess Process { get; } = process;

        public NodeProcessState State { get; set; } = NodeProcessState.Running;

        public bool IsAlive => State is NodeProcessState.Running or NodeProcessState.Stopping;

        public bool KillRequested { get; set; }

        public bool NetworkPaused { get; set; }

        public DateTimeOffset? ExitedAt { get; set; }

        public int? ExitCode { get; set; }

        public string? LastError { get; set; }

        /// <summary>Completes once the process has exited and the state says so.</summary>
        public Task Settled => _settled.Task;

        public void MarkSettled() => _settled.TrySetResult();

        public NodeProcessInfo Snapshot() => new(
            Name, nodeId, Process.Id, ControlUrl, State, NetworkPaused, startedAt, ExitedAt, ExitCode, LastError, output.Lines());
    }

    /// <summary>The last <see cref="OutputLines"/> lines a node wrote; written from the process's output threads.</summary>
    private sealed class OutputBuffer
    {
        private readonly Queue<string> _lines = new();

        public void Add(string line)
        {
            lock (_lines)
            {
                if (_lines.Count == OutputLines)
                {
                    _lines.Dequeue();
                }

                _lines.Enqueue(line);
            }
        }

        public string[] Lines()
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }
}
