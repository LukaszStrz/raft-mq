using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Storage;
using RaftMq.Transport;

namespace RaftMq.Engine;

/// <summary>
/// What <see cref="RaftNode.StartAsync"/> needs, as <see cref="RaftNodeBuilder"/> collects it.
/// </summary>
internal sealed record RaftNodeSettings(
    string ClusterName,
    NodeId? NodeId,
    BootstrapMode? Bootstrap,
    ClusterConfiguration? StaticConfiguration,
    ITransport Transport,
    IRaftStorage Storage,
    TimeProvider TimeProvider,
    ILoggerFactory LoggerFactory,
    RaftTimingOptions Timing,
    RaftReplicationOptions Replication,
    Random Random,
    IMessageSerializer Serializer);

/// <summary>
/// The node runtime around <see cref="RaftStateMachine"/>: one actor loop that steps the state
/// machine with received messages, timer ticks and proposals, hands storage writes to a
/// <see cref="StorageWriter"/> and sends what the writes allow.
/// </summary>
/// <remarks>
/// <para>
/// The loop never waits for storage. It applies the durability barrier itself: a message waits
/// until the storage writes it depends on are complete, and then leaves in the order it was made.
/// Every message reveals the node's term and vote, so it waits for the latest term-and-vote write.
/// An <see cref="AppendEntriesResult"/> also acknowledges log entries, so it waits for the latest
/// log write too. A leader's <see cref="AppendEntries"/> does not wait for its own log write
/// (dissertation §10.2.1): the leader counts its own log toward commit only once it is durable
/// (<see cref="LogPersisted"/>), so heartbeats and replication keep flowing while its disk is slow.
/// </para>
/// <para>
/// A storage write that fails stops the node: it can no longer keep the promises its messages
/// made. It then sends nothing more, as if it had crashed.
/// </para>
/// </remarks>
internal sealed partial class RaftNode : IRaftNode
{
    /// <summary>
    /// How many received messages may wait for the loop. Messages beyond it are dropped, which
    /// Raft tolerates like any other loss.
    /// </summary>
    internal const int InboundCapacity = 4096;

    private readonly string _clusterName;
    private readonly string _incarnation;
    private readonly RaftStateMachine _machine;
    private readonly ITransport _transport;
    private readonly IRaftStorage _storage;
    private readonly TimeProvider _time;
    private readonly IMessageSerializer _serializer;
    private readonly InboundEnvelopeFilter _filter;
    private readonly ILogger _logger;
    private readonly Channel<object> _events = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private readonly List<(long RequiredWrite, OutboundMessage Message)> _held = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly StorageWriter _writer;
    private readonly ITimer _timer;

    private Task _loop = Task.CompletedTask;
    private StatusBox _status;
    private long _commitIndex;
    private int _queuedMessages;
    private long _droppedMessages;
    private int _disposed;
    private int _busy;
    private int _pendingEvents;

    // Storage write numbers: the last one queued, the last one complete, and the last one that
    // stored a term or vote, or the log.
    private long _lastWrite;
    private long _durableWrite;
    private long _lastTermAndVoteWrite;
    private long _lastLogWrite;

    private RaftNode(RaftNodeSettings settings, RaftStateMachine machine, string incarnation)
    {
        _clusterName = settings.ClusterName;
        _incarnation = incarnation;
        _machine = machine;
        _transport = settings.Transport;
        _storage = settings.Storage;
        _time = settings.TimeProvider;
        _serializer = settings.Serializer;
        _logger = settings.LoggerFactory.CreateLogger<RaftNode>();
        _filter = new InboundEnvelopeFilter(
            settings.ClusterName,
            ProtocolVersion.Current,
            settings.Serializer,
            settings.LoggerFactory.CreateLogger<InboundEnvelopeFilter>());
        _status = new StatusBox(machine.Status);
        _commitIndex = machine.CommitIndex;
        _writer = new StorageWriter(settings.Storage, OnWriteCompleted);
        _timer = _time.CreateTimer(static state => ((RaftNode)state!).Post(Tick.Instance), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc/>
    public NodeId Id => _machine.Self;

    /// <inheritdoc/>
    public RaftRole Role => Volatile.Read(ref _status).Status.Role;

    /// <inheritdoc/>
    public NodeId? LeaderId => Volatile.Read(ref _status).Status.Leader;

    /// <inheritdoc/>
    public long Term => Volatile.Read(ref _status).Status.Term;

    /// <inheritdoc/>
    public ClusterConfiguration Configuration => _machine.Configuration;

    /// <inheritdoc/>
    public bool IsLeader => Role == RaftRole.Leader;

    /// <summary>
    /// Gets the highest index the node knows to be committed.
    /// </summary>
    internal long CommitIndex => Volatile.Read(ref _commitIndex);

    /// <summary>
    /// Gets how many received messages were dropped because the loop had
    /// <see cref="InboundCapacity"/> waiting.
    /// </summary>
    internal long DroppedMessageCount => Interlocked.Read(ref _droppedMessages);

    /// <summary>
    /// Gets the loop's task. It faults if the loop stopped on an error, such as a failed storage write.
    /// </summary>
    internal Task Completion => _loop;

    /// <summary>
    /// Gets whether the loop has nothing queued and is not handling anything, for tests that
    /// wait for nodes to settle.
    /// </summary>
    internal bool IsIdle => Volatile.Read(ref _busy) == 0 && Volatile.Read(ref _pendingEvents) == 0;

    /// <summary>
    /// Starts a node: loads its storage, chooses its id and configuration, joins the transport and
    /// starts the loop. The node owns the transport and storage, and disposes them if the start fails.
    /// </summary>
    public static async Task<RaftNode> StartAsync(RaftNodeSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        RaftNode? node = null;
        try
        {
            node = await CreateAsync(settings, cancellationToken).ConfigureAwait(false);
            var context = new TransportContext(settings.ClusterName, node.Id, node.OnMessageAsync);
            await settings.Transport.StartAsync(context, cancellationToken).ConfigureAwait(false);
            node._loop = Task.Run(node.RunAsync, CancellationToken.None);
            return node;
        }
        catch
        {
            if (node is not null)
            {
                await node.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await settings.Transport.DisposeAsync().ConfigureAwait(false);
                await settings.Storage.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Queues an input for the loop, such as a proposal. Returns <see langword="false"/> once the
    /// node is stopping.
    /// </summary>
    internal bool Post(RaftInput input) => Enqueue(input);

    /// <summary>
    /// Stops the node: stops the transport, waits for the loop, stops the timer, cancels pending
    /// storage writes and disposes the storage. Messages still waiting for a write are dropped.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await DisposeQuietlyAsync(_transport).ConfigureAwait(false);
        _events.Writer.TryComplete();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already logged by the loop.
        }

        await _timer.DisposeAsync().ConfigureAwait(false);

        await _writer.DisposeAsync().ConfigureAwait(false);
        await DisposeQuietlyAsync(_storage).ConfigureAwait(false);
        _stopping.Dispose();
    }

    /// <summary>
    /// The cluster incarnation of a configuration formed without the bootstrap handshake: a hash
    /// of its voters, so that every node given the same voters computes the same value.
    /// </summary>
    internal static string IncarnationOf(ClusterConfiguration configuration)
    {
        var text = string.Join(',', configuration.Voters);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static async Task<RaftNode> CreateAsync(RaftNodeSettings settings, CancellationToken ct)
    {
        var storage = settings.Storage;
        var state = await storage.LoadAsync(ct).ConfigureAwait(false);
        var self = ChooseId(settings, state);

        ClusterConfiguration configuration;
        string incarnation;
        if (state.Configuration is { } stored)
        {
            configuration = stored.Configuration;
            incarnation = stored.Incarnation;
        }
        else
        {
            configuration = settings.StaticConfiguration ?? Bootstrap(settings.Bootstrap, self);
            incarnation = IncarnationOf(configuration);
            await storage.SaveConfigurationAsync(new PersistedConfiguration(incarnation, configuration), ct).ConfigureAwait(false);
        }

        var log = new List<LogEntry>();
        for (var next = state.FirstLogIndex; next <= state.LastLogIndex;)
        {
            var batch = await storage.ReadAsync(next, 1024, ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }

            log.AddRange(batch);
            next += batch.Count;
        }

        var machine = new RaftStateMachine(
            self,
            configuration,
            settings.Timing,
            settings.Replication,
            settings.Random,
            state,
            log,
            settings.TimeProvider.GetUtcNow());
        return new RaftNode(settings, machine, incarnation);
    }

    private static NodeId ChooseId(RaftNodeSettings settings, RaftStorageState state)
    {
        if (settings.StaticConfiguration is not null)
        {
            return settings.NodeId ?? throw new InvalidOperationException("A static configuration needs the node's id.");
        }

        if (!settings.Storage.IsDurable)
        {
            var id = NodeId.New();
            if (settings.NodeId is { } ignored)
            {
                LogFreshIdForVolatileStorage(settings.LoggerFactory.CreateLogger<RaftNode>(), ignored, id);
            }

            return id;
        }

        if (settings.NodeId is { } configured)
        {
            return configured;
        }

        if (state.CurrentTerm > 0 || state.LastLogIndex > 0 || state.Configuration is not null || state.Snapshot is not null)
        {
            throw new InvalidOperationException("The storage holds the state of an earlier node. Set that node's id with WithNodeId.");
        }

        return NodeId.New();
    }

    private static ClusterConfiguration Bootstrap(BootstrapMode? mode, NodeId self)
    {
        if (ReferenceEquals(mode, BootstrapMode.Single))
        {
            return new ClusterConfiguration([self], [], []);
        }

        throw new InvalidOperationException($"Bootstrap mode {mode?.ToString() ?? "(none)"} is not supported.");
    }

    private static async ValueTask DisposeQuietlyAsync(IAsyncDisposable disposable)
    {
        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Stopping anyway; the component reports its own failures.
        }
    }

    private ValueTask OnMessageAsync(InboundMessage message)
    {
        if (!_filter.TryAccept(message.Payload, out var envelope)
            || envelope.From == Id
            || (envelope.To is { } to && to != Id)
            || envelope.Body is not (RequestVote or RequestVoteResult or AppendEntries or AppendEntriesResult))
        {
            return default;
        }

        if (Interlocked.Increment(ref _queuedMessages) > InboundCapacity)
        {
            Interlocked.Decrement(ref _queuedMessages);
            Interlocked.Increment(ref _droppedMessages);
            return default;
        }

        if (!Enqueue(ReceivedMessage.FromEnvelope(envelope)))
        {
            Interlocked.Decrement(ref _queuedMessages);
        }

        return default;
    }

    private void OnWriteCompleted(StorageWrite write, Exception? error) =>
        Enqueue(new WriteCompleted(write, error));

    private bool Enqueue(object item)
    {
        Interlocked.Increment(ref _pendingEvents);
        if (_events.Writer.TryWrite(item))
        {
            return true;
        }

        Interlocked.Decrement(ref _pendingEvents);
        return false;
    }

    private async Task RunAsync()
    {
        var reader = _events.Reader;
        var ct = _stopping.Token;
        try
        {
            ScheduleTick();
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                Volatile.Write(ref _busy, 1);
                while (reader.TryRead(out var item))
                {
                    Interlocked.Decrement(ref _pendingEvents);
                    await HandleAsync(item, ct).ConfigureAwait(false);
                }

                ScheduleTick();
                Volatile.Write(ref _busy, 0);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            LogLoopFailed(_logger, ex, Id);
            throw;
        }
    }

    private async ValueTask HandleAsync(object item, CancellationToken ct)
    {
        switch (item)
        {
            case ReceivedMessage message:
                Interlocked.Decrement(ref _queuedMessages);
                await StepAsync(message, ct).ConfigureAwait(false);
                break;
            case RaftInput input:
                await StepAsync(input, ct).ConfigureAwait(false);
                break;
            case WriteCompleted { Error: { } error }:
                throw new InvalidOperationException("A storage write failed, so the node stopped.", error);
            case WriteCompleted { Write: var write }:
                _durableWrite = write.Sequence;
                await SendReleasedAsync(ct).ConfigureAwait(false);
                if (write.Log is { Entries: [.., var last] })
                {
                    await StepAsync(new LogPersisted(last.Index, last.Term), ct).ConfigureAwait(false);
                }

                break;
        }
    }

    private async ValueTask StepAsync(RaftInput input, CancellationToken ct)
    {
        var result = _machine.Step(input, _time.GetUtcNow());
        if (result.IsEmpty)
        {
            return;
        }

        if (result.Persist is not null || result.Log is not null)
        {
            var sequence = ++_lastWrite;
            if (result.Persist is not null)
            {
                _lastTermAndVoteWrite = sequence;
            }

            if (result.Log is not null)
            {
                _lastLogWrite = sequence;
            }

            _writer.Enqueue(new StorageWrite(sequence, result.Persist, result.Log));
        }

        if (result.StatusChanged is { } status)
        {
            Volatile.Write(ref _status, new StatusBox(status));
            LogStatusChanged(_logger, Id, status.Role, status.Term, status.Leader);
        }

        if (result.CommitIndex is { } commit)
        {
            Volatile.Write(ref _commitIndex, commit);
        }

        foreach (var message in result.Messages)
        {
            var required = message.Body is AppendEntriesResult
                ? Math.Max(_lastTermAndVoteWrite, _lastLogWrite)
                : _lastTermAndVoteWrite;
            if (required <= _durableWrite)
            {
                await SendAsync(message, ct).ConfigureAwait(false);
            }
            else
            {
                _held.Add((required, message));
            }
        }
    }

    private async ValueTask SendReleasedAsync(CancellationToken ct)
    {
        if (_held.Count == 0)
        {
            return;
        }

        var released = 0;
        foreach (var (required, message) in _held)
        {
            if (required <= _durableWrite)
            {
                released++;
                await SendAsync(message, ct).ConfigureAwait(false);
            }
        }

        if (released > 0)
        {
            _held.RemoveAll(h => h.RequiredWrite <= _durableWrite);
        }
    }

    private async ValueTask SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var envelope = new Envelope(ProtocolVersion.Current, _clusterName, Id, message.To, message.Term, _incarnation, message.Body);
        try
        {
            await _transport.SendAsync(message.To, _serializer.Serialize(envelope), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Raft tolerates a lost message; the transport reports its own trouble.
            LogSendFailed(_logger, ex, envelope.Type, message.To);
        }
    }

    private void ScheduleTick()
    {
        var due = _machine.NextDeadline - _time.GetUtcNow();
        if (due <= TimeSpan.Zero)
        {
            Post(Tick.Instance);
        }
        else
        {
            _timer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information, Message = "Node {Node} is now {Role} in term {Term}, leader {Leader}.")]
    private static partial void LogStatusChanged(ILogger logger, NodeId node, RaftRole role, long term, NodeId? leader);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Critical, Message = "Node {Node} stopped: its event loop failed.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception, NodeId node);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Debug, Message = "Sending {Type} to {Recipient} failed.")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, MessageType type, NodeId recipient);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Warning, Message = "Ignoring node id {Configured}: the storage is not durable, so the node starts as the new node {Fresh}.")]
    private static partial void LogFreshIdForVolatileStorage(ILogger logger, NodeId configured, NodeId fresh);

    private sealed record StatusBox(RaftStatus Status);

    private sealed record WriteCompleted(StorageWrite Write, Exception? Error);
}
