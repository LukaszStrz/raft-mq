using System.Globalization;
using System.Threading.Channels;
using RaftMq.Discovery;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Monitoring;

/// <summary>
/// Watches the cluster live: a passive <see cref="DiscoveryObserver"/> on the control channel (it
/// never sends, so no node counts it) plus a poll of every node's <c>GET /status</c> and <c>GET /kv</c>
/// each <see cref="DashboardSettings.PollInterval"/>, and at once when a node process changes.
/// Each round updates <see cref="View"/> and raises <see cref="Changed"/>; the Blazor page then
/// pushes the new view to the browser over its SignalR connection.
/// </summary>
/// <remarks>
/// It polls the nodes this dashboard started and any other node whose <c>Announce</c> carried a
/// <c>controlUrl</c> on the loopback address, so nodes started by hand in a terminal show up too.
/// Control URLs anywhere else are ignored: the dashboard does not call addresses that any publisher
/// on the broker could have put there.
/// </remarks>
internal sealed partial class ClusterMonitor : BackgroundService
{
    /// <summary>The discovery metadata key in which the sample node announces its control endpoint.</summary>
    public const string ControlUrlMetadataKey = "controlUrl";

    /// <summary>How long a member may go unheard before it shows as stale: three discovery heartbeats.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);

    /// <summary>How long one node's status and key/values may take.</summary>
    public static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait before trying to start the observer again after it failed.</summary>
    public static readonly TimeSpan ObserverRetryDelay = TimeSpan.FromSeconds(5);

    private readonly DashboardSettings _settings;
    private readonly NodeProcessManager _manager;
    private readonly INodeControlClient _control;
    private readonly Func<CancellationToken, Task<DiscoveryObserver>> _startObserver;
    private readonly TimeProvider _time;
    private readonly ILogger<ClusterMonitor> _logger;
    private readonly ClusterTracker _tracker = new(StaleAfter);
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
    });

    private DiscoveryObserver? _observer;
    private volatile ClusterView _view = ClusterView.Empty;
    private volatile string? _observerError;

    public ClusterMonitor(
        DashboardSettings settings,
        NodeProcessManager manager,
        INodeControlClient control,
        Func<CancellationToken, Task<DiscoveryObserver>> startObserver,
        TimeProvider time,
        ILogger<ClusterMonitor> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(startObserver);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _manager = manager;
        _control = control;
        _startObserver = startObserver;
        _time = time;
        _logger = logger;
        _manager.Changed += OnProcessesChanged;
    }

    /// <summary>Raised, from the monitor's loop, after each round and when the observer connects or fails.</summary>
    public event EventHandler? Changed;

    /// <summary>The cluster as of the latest round.</summary>
    public ClusterView View => _view;

    /// <summary>Whether the passive observer listens on the control channel.</summary>
    public bool ObserverConnected => Volatile.Read(ref _observer) is not null;

    /// <summary>Why the observer could not start, while it retries; <see langword="null"/> otherwise.</summary>
    public string? ObserverError => _observerError;

    /// <summary>
    /// Sets <paramref name="key"/> to <paramref name="value"/>, or deletes it when <paramref name="value"/>
    /// is <see langword="null"/>, through the node <paramref name="via"/>: a follower forwards it to the
    /// leader. Returns the previous value; throws <see cref="HttpRequestException"/> with the node's reason.
    /// </summary>
    public async Task<string?> WriteAsync(NodeId via, string key, string? value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var row = _view.Nodes.FirstOrDefault(row => row.Id == via)
            ?? throw new InvalidOperationException("The dashboard does not know that node.");
        var url = row.ControlUrl ?? throw new InvalidOperationException($"{row.Name} has no control endpoint the dashboard can reach.");
        try
        {
            return await _control.WriteAsync(url, key, value, ct).ConfigureAwait(false);
        }
        finally
        {
            Wake();
        }
    }

    /// <summary>
    /// Reads a page of the Raft log that <paramref name="node"/> holds, from its own control endpoint:
    /// from <paramref name="from"/>, or the newest <paramref name="limit"/> entries when it is
    /// <see langword="null"/>. Throws <see cref="HttpRequestException"/> with the node's reason.
    /// </summary>
    public async Task<NodeLogReport> ReadLogAsync(NodeId node, long? from, int limit, CancellationToken ct)
    {
        var row = _view.Nodes.FirstOrDefault(row => row.Id == node)
            ?? throw new InvalidOperationException("The dashboard does not know that node.");
        var url = row.ControlUrl ?? throw new InvalidOperationException($"{row.Name} has no control endpoint the dashboard can reach.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PollTimeout);
        return await _control.GetLogAsync(url, from, limit, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>Runs one round: polls every node, then updates <see cref="View"/>.</summary>
    internal async Task PollOnceAsync(CancellationToken ct)
    {
        await _pollLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var heard = Heard();
            var processes = _manager.Nodes;
            var targets = processes
                .Where(static process => process.IsAlive)
                .Select(static process => process.ControlUrl)
                .Concat(heard.Select(static node => node.ControlUrl).OfType<Uri>())
                .Distinct()
                .ToList();
            var polled = await Task.WhenAll(targets.Select(url => PollAsync(url, ct))).ConfigureAwait(false);

            // Read the processes again: one may have exited while the polls ran.
            var sample = new ClusterSample(_time.GetUtcNow(), heard, polled, _manager.Nodes);
            _view = _tracker.Update(sample);
        }
        finally
        {
            _pollLock.Release();
        }

        OnChanged();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _observer, null) is { } observer)
        {
            await observer.DisposeAsync().ConfigureAwait(false);
        }
    }

    public override void Dispose()
    {
        _manager.Changed -= OnProcessesChanged;
        _pollLock.Dispose();
        base.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ObserveAsync(stoppingToken), PollLoopAsync(stoppingToken));

    /// <summary>Starts the observer, retrying while the broker is not reachable.</summary>
    private async Task ObserveAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var observer = await _startObserver(ct).ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref _observer, observer, null) is not null)
                {
                    await observer.DisposeAsync().ConfigureAwait(false);
                }

                _observerError = null;
                OnChanged();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogObserverFailed(ex);
                _observerError = ex.Message;
                OnChanged();
            }

            try
            {
                await Task.Delay(ObserverRetryDelay, _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPollFailed(ex);
            }

            using var interval = new CancellationTokenSource(_settings.PollInterval, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, interval.Token);
            try
            {
                await _wake.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The interval passed without a wake-up: time for the next round.
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private List<HeardNode> Heard()
    {
        if (Volatile.Read(ref _observer) is not { } observer)
        {
            return [];
        }

        return [.. observer.Nodes.Select(static node => new HeardNode(
            node.Id,
            node.Incarnation,
            node.Term,
            node.IsLeader,
            node.LastSeen,
            node.Metadata.TryGetValue(ControlUrlMetadataKey, out var text) ? LoopbackUrl(text) : null))];
    }

    /// <summary>An announced control URL, if it is plain HTTP on the loopback address; else <see langword="null"/>.</summary>
    internal static Uri? LoopbackUrl(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttp || !url.IsLoopback)
        {
            return null;
        }

        // Control URLs end in a slash, so relative paths such as "status" resolve under them.
        return url.AbsolutePath.EndsWith('/') ? url : new Uri(url.GetLeftPart(UriPartial.Path) + "/");
    }

    private async Task<PolledNode> PollAsync(Uri url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PollTimeout);
        try
        {
            var status = _control.GetStatusAsync(url, timeout.Token);
            var items = _control.GetItemsAsync(url, timeout.Token);
            await Task.WhenAll(status, items).ConfigureAwait(false);
            return new PolledNode(url, status.Result, items.Result, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PolledNode(url, null, null, string.Create(
                CultureInfo.InvariantCulture,
                $"No answer within {PollTimeout.TotalSeconds:0} s"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever one node answers (or fails to), it stays that node's row: the round goes on.
            return new PolledNode(url, null, null, ex.Message);
        }
    }

    private void OnProcessesChanged(object? sender, EventArgs e) => Wake();

    private void Wake() => _wake.Writer.TryWrite(true);

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private void LogObserverFailed(Exception ex) => LogObserverFailed(_logger, ex, ObserverRetryDelay);

    private void LogPollFailed(Exception ex) => LogPollFailed(_logger, ex);

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Could not start the passive observer; retrying in {Delay}")]
    private static partial void LogObserverFailed(ILogger logger, Exception exception, TimeSpan delay);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "A monitor round failed")]
    private static partial void LogPollFailed(ILogger logger, Exception exception);
}
