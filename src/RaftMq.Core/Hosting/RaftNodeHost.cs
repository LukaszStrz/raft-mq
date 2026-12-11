using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RaftMq.Engine;
using RaftMq.Storage;

namespace RaftMq.Hosting;

/// <summary>
/// The hosted service that runs the node <see cref="Microsoft.Extensions.DependencyInjection.RaftMqServiceCollectionExtensions.AddRaftMq"/>
/// registers, and the <see cref="IRaftNode"/> the service provider hands out, which always talks to
/// the node it runs now.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="StartAsync"/> starts the first node, so that a node that cannot start (a broker that
/// cannot be reached, storage that belongs to another id, a batch that does not fit the transport)
/// stops the host from starting. A supervisor then waits for the node's loop to end. A node ends
/// its loop on its own only when it gave up its identity and wiped its storage (removed, bootstrap
/// timed out, cluster dissolved) or after a failure. In the first case the supervisor starts a
/// new node with a new id, retrying with backoff while the start fails; in the second, it leaves
/// the stopped node in place, as a crashed process would be.
/// </para>
/// <para>
/// <see cref="StopAsync"/> stops the supervisor first, so that no new node starts during the
/// shutdown, then leaves the cluster with the current node (<see cref="RaftMqOptions.LeaveOnShutdown"/>)
/// and disposes it.
/// </para>
/// <para>
/// With <c>UseFileStorage</c> the host keeps the node's id in the storage directory
/// (<see cref="NodeIdFile"/>): it stores the first node's id, and a replacement node's id before
/// that node starts, so that the next process resumes as the node the storage belongs to.
/// </para>
/// </remarks>
internal sealed partial class RaftNodeHost : IHostedService
{
    private static readonly TimeSpan RestartDelayMin = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RestartDelayMax = TimeSpan.FromSeconds(30);

    private readonly IServiceProvider _services;
    private readonly RaftMqRegistration _registration;
    private readonly IOptions<RaftMqOptions> _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IMeterFactory? _meterFactory;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Task _supervisor = Task.CompletedTask;
    private Current? _current;
    private int _left;
    private int _disposed;

    public RaftNodeHost(IServiceProvider services, RaftMqRegistration registration, IOptions<RaftMqOptions> options)
    {
        _services = services;
        _registration = registration;
        _options = options;
        _loggerFactory = (ILoggerFactory?)services.GetService(typeof(ILoggerFactory)) ?? NullLoggerFactory.Instance;
        _timeProvider = (TimeProvider?)services.GetService(typeof(TimeProvider)) ?? TimeProvider.System;
        _meterFactory = (IMeterFactory?)services.GetService(typeof(IMeterFactory));
        _logger = _loggerFactory.CreateLogger("RaftMq.Hosting");
    }

    /// <summary>
    /// Gets the state machine of the current node.
    /// </summary>
    internal IStateMachine CurrentStateMachine => Node().StateMachine;

    /// <summary>
    /// Gets the current node, for tests.
    /// </summary>
    internal RaftNode? CurrentNode => Volatile.Read(ref _current)?.Node;

    /// <summary>
    /// Gets whether the application made the node leave the cluster, so that the host starts no
    /// new node once it has left.
    /// </summary>
    internal bool HasLeft => Volatile.Read(ref _left) != 0;

    /// <summary>
    /// Starts the first node, then a supervisor that replaces nodes that gave up their identity.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_current is not null)
            {
                throw new InvalidOperationException("The Raft node host is already started.");
            }

            var options = _options.Value;
            var id = options.NodeId;
            if (_registration.NodeIdPath is { } path)
            {
                id = await ChooseStoredIdAsync(path, id, cancellationToken).ConfigureAwait(false);
            }

            var first = await StartNodeAsync(options, id, cancellationToken).ConfigureAwait(false);
            Attach(first);
            _supervisor = Task.Run(() => SuperviseAsync(first), CancellationToken.None);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Stops replacing nodes, leaves the cluster if the options say so, and disposes the node.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _supervisor.WaitAsync(cancellationToken).ConfigureAwait(false);

        var current = Volatile.Read(ref _current);
        if (current is null)
        {
            return;
        }

        if (ShouldLeave(current))
        {
            try
            {
                LogLeaving(_logger, current.Node.Id);
                await current.Node.LeaveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
            {
                LogLeaveFailed(_logger, ex, current.Node.Id);
            }
        }

        await StopNodeAsync(current).ConfigureAwait(false);
    }

    /// <summary>
    /// Chooses the first node's id when the storage keeps it in <paramref name="path"/>, and stores
    /// it there before the node starts: the stored id, else the configured one, else a new id.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Neither id exists but the storage holds an earlier node's state, which a new id must not take over.
    /// </exception>
    private async Task<NodeId> ChooseStoredIdAsync(string path, NodeId? configured, CancellationToken cancellationToken)
    {
        if (NodeIdFile.Read(path) is { } stored)
        {
            if (configured is { } other && other != stored)
            {
                LogStoredIdUsed(_logger, stored, other);
            }

            return stored;
        }

        if (configured is not { } id)
        {
            // Stored before the node starts, so a crash never leaves state without its id; so the
            // storage is checked here, as the builder would check it for a node with no id.
            var storage = _registration.StorageFactory(_services);
            try
            {
                var state = await storage.LoadAsync(cancellationToken).ConfigureAwait(false);
                if (RaftNode.HoldsNodeState(state))
                {
                    throw new InvalidOperationException(
                        $"The storage holds the state of an earlier node, but '{path}' does not name it. Set that node's id in RaftMqOptions.NodeId.");
                }
            }
            finally
            {
                await storage.DisposeAsync().ConfigureAwait(false);
            }

            id = NodeId.New();
        }

        NodeIdFile.Write(path, id);
        return id;
    }

    /// <summary>
    /// Gets whether the host makes <paramref name="current"/> leave the cluster as it stops:
    /// <see cref="RaftMqOptions.LeaveOnShutdown"/>, or by default only when its storage does not
    /// outlive the process; never when the node already stopped, or when it is the only voter,
    /// which cannot leave.
    /// </summary>
    private bool ShouldLeave(Current current)
    {
        if (!(_options.Value.LeaveOnShutdown ?? !current.DurableStorage)
            || current.Node.IsRemoved
            || current.Node.Completion.IsCompleted)
        {
            return false;
        }

        var voters = current.Node.Configuration.Voters;
        return !(voters.Count == 1 && voters.Contains(current.Node.Id));
    }

    /// <summary>
    /// Waits for each node to end its loop, and starts a new node with a new id after a node that
    /// gave up its identity, until the host stops.
    /// </summary>
    private async Task SuperviseAsync(Current current)
    {
        var stopping = _stopping.Token;
        try
        {
            while (true)
            {
                try
                {
                    await current.Node.Completion.WaitAsync(stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // The node logged why its loop failed.
                }

                if (stopping.IsCancellationRequested)
                {
                    return;
                }

                if (!current.Node.IsRemoved)
                {
                    LogNodeFailed(_logger, current.Node.Id);
                    return;
                }

                if (Volatile.Read(ref _left) != 0)
                {
                    LogNodeLeft(_logger, current.Node.Id);
                    return;
                }

                var next = await RestartAsync(current, stopping).ConfigureAwait(false);
                if (next is null)
                {
                    return;
                }

                current = next;
            }
        }
        catch (Exception ex)
        {
            LogSupervisorFailed(_logger, ex);
        }
    }

    /// <summary>
    /// Replaces a node that gave up its identity with a new node under a new id, retrying with
    /// backoff while the start fails.
    /// </summary>
    /// <returns>The new node, or <see langword="null"/> if the host stopped first.</returns>
    private async Task<Current?> RestartAsync(Current previous, CancellationToken stopping)
    {
        await _lifecycle.WaitAsync(stopping).ConfigureAwait(false);
        try
        {
            await DisposeAsync(previous).ConfigureAwait(false);
            var delay = RestartDelayMin;
            while (true)
            {
                var id = NodeId.New();
                LogRestarting(_logger, previous.Node.Id, id);
                try
                {
                    // Stored before the start, so the new node's state is never left under the
                    // removed id. A crash after the old node's wipe but before this write leaves
                    // the removed id with empty storage: the next start runs under it, the cluster
                    // answers Removed, and the host replaces that node and stores the new id.
                    if (_registration.NodeIdPath is { } path)
                    {
                        NodeIdFile.Write(path, id);
                    }

                    var next = await StartNodeAsync(_options.Value, id, stopping).ConfigureAwait(false);
                    Attach(next);
                    return next;
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    LogRestartFailed(_logger, ex, id, delay);
                }

                await Task.Delay(delay, _timeProvider, stopping).ConfigureAwait(false);
                delay = delay * 2 < RestartDelayMax ? delay * 2 : RestartDelayMax;
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Creates a transport, storage and state machine and starts a node with them.
    /// </summary>
    private async Task<Current> StartNodeAsync(RaftMqOptions options, NodeId? id, CancellationToken cancellationToken)
    {
        var transportFactory = _registration.TransportFactory
            ?? throw new InvalidOperationException("The Raft node has no transport. Call a transport's Use... method (such as UseInMemoryTransport or UseRabbitMq) on the builder AddRaftMq returned.");
        var stateMachineFactory = _registration.StateMachineFactory
            ?? throw new InvalidOperationException("The Raft node has no state machine. Call UseStateMachine on the builder AddRaftMq returned.");

        var stateMachine = stateMachineFactory(_services);
        try
        {
            var builder = new RaftNodeBuilder(options.ClusterName)
                .WithBootstrap(options.Bootstrap)
                .UseStateMachine(stateMachine)
                .UseTimeProvider(_timeProvider)
                .UseLoggerFactory(_loggerFactory)
                .WithAutoMembership(options.AutoMembership)
                .WithProposalForwarding(options.ProposalForwarding)
                .WithTiming(options.ToTiming())
                .WithReplication(options.ToReplication());
            if (id is { } nodeId)
            {
                builder.WithNodeId(nodeId);
            }

            if (_meterFactory is not null)
            {
                builder.UseMeterFactory(_meterFactory);
            }

            foreach (var (key, value) in options.Metadata)
            {
                builder.WithMetadata(key, value);
            }

            // The node owns the transport and storage from here, and disposes them if it fails to start.
            var transport = transportFactory(_services);
            IRaftStorage storage;
            try
            {
                storage = _registration.StorageFactory(_services);
            }
            catch
            {
                await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var durable = storage.IsDurable;
            builder.UseTransport(transport).UseStorage(storage);
            var node = (RaftNode)await builder.StartAsync(cancellationToken).ConfigureAwait(false);
            LogStarted(_logger, node.Id, options.ClusterName);
            return new Current(node, stateMachine, durable);
        }
        catch
        {
            await DisposeStateMachineAsync(stateMachine).ConfigureAwait(false);
            throw;
        }
    }

    private async Task StopNodeAsync(Current current)
    {
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await DisposeAsync(current).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private static async Task DisposeAsync(Current current)
    {
        if (Interlocked.Exchange(ref current.Disposed, 1) != 0)
        {
            return;
        }

        await current.Node.DisposeAsync().ConfigureAwait(false);
        await DisposeStateMachineAsync(current.StateMachine).ConfigureAwait(false);
    }

    private static async ValueTask DisposeStateMachineAsync(IStateMachine stateMachine)
    {
        if (stateMachine is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (stateMachine is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private Current Node() => Volatile.Read(ref _current)
        ?? throw new InvalidOperationException("The Raft node has not started yet: it starts when the host starts.");

    /// <summary>
    /// A node the host started, with the state machine created for it.
    /// </summary>
    private sealed class Current(RaftNode node, IStateMachine stateMachine, bool durableStorage)
    {
        public int Disposed;

        public RaftNode Node { get; } = node;

        public IStateMachine StateMachine { get; } = stateMachine;

        /// <summary>Gets whether the node's storage outlives the process.</summary>
        public bool DurableStorage { get; } = durableStorage;
    }

    [LoggerMessage(EventId = 5001, Level = LogLevel.Information, Message = "Started Raft node {Node} of cluster {Cluster}.")]
    private static partial void LogStarted(ILogger logger, NodeId node, string cluster);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Information, Message = "Node {Node} is leaving the cluster because the host is stopping.")]
    private static partial void LogLeaving(ILogger logger, NodeId node);

    [LoggerMessage(EventId = 5003, Level = LogLevel.Warning, Message = "Node {Node} could not leave the cluster on shutdown; it stops as a member.")]
    private static partial void LogLeaveFailed(ILogger logger, Exception exception, NodeId node);

    [LoggerMessage(EventId = 5004, Level = LogLevel.Information, Message = "Node {Previous} gave up its identity; starting a new node {Next}.")]
    private static partial void LogRestarting(ILogger logger, NodeId previous, NodeId next);

    [LoggerMessage(EventId = 5005, Level = LogLevel.Error, Message = "Starting node {Node} failed; trying again with a new id in {Delay}.")]
    private static partial void LogRestartFailed(ILogger logger, Exception exception, NodeId node, TimeSpan delay);

    [LoggerMessage(EventId = 5006, Level = LogLevel.Critical, Message = "Node {Node} stopped after a failure and is not restarted; its calls fail until the application restarts.")]
    private static partial void LogNodeFailed(ILogger logger, NodeId node);

    [LoggerMessage(EventId = 5007, Level = LogLevel.Information, Message = "Node {Node} left the cluster; no new node is started.")]
    private static partial void LogNodeLeft(ILogger logger, NodeId node);

    [LoggerMessage(EventId = 5009, Level = LogLevel.Information, Message = "Starting as node {Stored}, the id stored with the node's file storage, instead of the configured id {Configured}.")]
    private static partial void LogStoredIdUsed(ILogger logger, NodeId stored, NodeId configured);

    [LoggerMessage(EventId = 5008, Level = LogLevel.Critical, Message = "The Raft node supervisor failed; nodes that give up their identity are no longer replaced.")]
    private static partial void LogSupervisorFailed(ILogger logger, Exception exception);
}
