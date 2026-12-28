using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RaftMq.Discovery;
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
    IMessageSerializer Serializer,
    IStateMachine StateMachine,
    ImmutableDictionary<string, string> Metadata,
    bool ForwardProposals = true,
    IMeterFactory? MeterFactory = null);

/// <summary>
/// The node runtime around <see cref="RaftStateMachine"/>: one actor loop that steps the state
/// machine with received messages, timer ticks and proposals, hands storage writes to a
/// <see cref="StorageWriter"/>, sends what the writes allow, and hands committed entries to the
/// <see cref="Applier"/>.
/// </summary>
/// <remarks>
/// <para>
/// The loop never waits for the application either: the <see cref="Applier"/> applies committed
/// entries on its own loop, and events are raised by an <see cref="EventDispatcher"/> on the
/// thread pool, so neither a slow apply nor a blocking event handler delays heartbeats.
/// </para>
/// <para>
/// The loop never waits for storage. It applies the durability barrier itself: a message waits
/// until the storage writes it depends on are complete. Held messages leave in the order they were
/// made, but a later message that depends on nothing pending may overtake them; the transport may
/// reorder messages anyway, and no durability promise depends on the order.
/// Every message reveals the node's term and vote, so it waits for the latest term-and-vote write.
/// An <see cref="AppendEntriesResult"/> also acknowledges log entries, so it waits for the latest
/// log write too. A leader's <see cref="AppendEntries"/> does not wait for its own log write
/// (dissertation §10.2.1): the leader counts its own log toward commit only once it is durable
/// (<see cref="LogPersisted"/>), so heartbeats and replication keep flowing while its disk is slow.
/// </para>
/// <para>
/// A storage write that fails, an applier that cannot go on (such as a snapshot from the leader that
/// cannot be restored), or any other error in the loop, stops the node: it can no longer
/// keep the promises its messages made. It disposes its transport, refuses further inputs and
/// reports itself as a follower with no leader, as if it had crashed. Proposals still waiting for
/// their result fail with <see cref="ProposalOutcomeUnknownException"/>.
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
    private string _incarnation;
    private readonly RaftStateMachine _machine;
    private readonly ITransport _transport;
    private readonly IRaftStorage _storage;
    private readonly TimeProvider _time;
    private readonly IMessageSerializer _serializer;
    private readonly InboundEnvelopeFilter _filter;
    private readonly ILogger _logger;
    private readonly Channel<object> _events = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private readonly List<(long RequiredWrite, OutboundMessage Message)> _held = [];
    private readonly List<ProposeRequest> _pausedProposals = [];
    private readonly List<TaskCompletionSource<bool>> _transferWaiters = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly StorageWriter _writer;
    private readonly ITimer _timer;
    private readonly Applier _applier;
    private readonly EventDispatcher _dispatcher;
    private readonly int _maxBatchBytes;
    private readonly Dictionary<Guid, TaskCompletionSource<long>> _reads = [];
    private readonly bool _forwardProposals;
    private readonly TimeSpan _forwardTimeout;
    private readonly ProposalClient _client;
    private readonly TimeSpan _retryWindow;
    private readonly SnapshotStore _snapshots;
    private readonly int _snapshotChunkBytes;
    private readonly TimeSpan _staleNodeTimeout;
    private readonly RaftMetrics _metrics;
    private readonly List<(long Index, Activity Activity)> _tracedProposals = [];

    private Task _loop = Task.CompletedTask;
    private StatusBox _status;
    private bool _degraded;
    private long _commitIndex;
    private long _lastLogIndex;
    private long _durableLogIndex;
    private long _storedLogIndex;
    private readonly List<(long Sequence, long Floor)> _pendingReplacements = [];
    private long _logBaseIndex;
    private bool _holdsSnapshots;
    private long _handedToApplier;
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

    private RaftNode(
        RaftNodeSettings settings,
        RaftStateMachine machine,
        PersistedConfiguration? configuration,
        RaftStorageState state,
        ClientSessions sessions,
        SplitBootstrapState split,
        long snapshotBytes)
    {
        _clusterName = settings.ClusterName;
        _incarnation = configuration?.Incarnation ?? string.Empty;
        _incarnationSet = configuration?.Configuration.Voters ?? [];
        _lockedSet = state.BootstrapLock ?? [];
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
            settings.LoggerFactory.CreateLogger<InboundEnvelopeFilter>(),
            settings.TimeProvider);
        _metrics = settings.MeterFactory is { } meterFactory ? RaftMetrics.For(meterFactory) : RaftMetrics.Shared;
        MetricTags =
        [
            new KeyValuePair<string, object?>("raftmq.cluster", settings.ClusterName),
            new KeyValuePair<string, object?>("raftmq.node", machine.Self.ToString()),
        ];
        _status = new StatusBox(machine.Status);
        _configuration = machine.Configuration;
        _commitIndex = machine.CommitIndex;
        _handedToApplier = machine.CommitIndex;
        _lastLogIndex = machine.Log.LastIndex;
        _durableLogIndex = machine.Log.LastIndex;
        _storedLogIndex = machine.Log.LastIndex;
        _logBaseIndex = machine.Log.BaseIndex;
        _maxBatchBytes = settings.Replication.MaxBatchBytes;
        _forwardProposals = settings.ForwardProposals;
        _autoMembership = settings.Replication.AutoMembership;
        _leaveTimeout = settings.Timing.LeaveTimeout;
        _forwardTimeout = settings.Timing.ElectionTimeoutMax * 2;
        _retryWindow = settings.Timing.ProposalRetryWindow;
        _client = new ProposalClient(_retryWindow, settings.TimeProvider);
        _snapshots = new SnapshotStore(settings.Storage, machine.Snapshot, snapshotBytes);
        _snapshotChunkBytes = settings.Replication.SnapshotChunkBytes;
        _staleNodeTimeout = settings.Timing.StaleNodeTimeout;

        // The state machine and the sessions hold the stored snapshot, if any, which the log starts after.
        _applier = new Applier(
            settings.StateMachine,
            machine.CommitIndex,
            sessions,
            settings.LoggerFactory.CreateLogger<Applier>(),
            new SnapshotPolicy(
                _snapshots,
                settings.Replication.SnapshotThresholdEntries,
                settings.Replication.SnapshotThresholdBytes,
                settings.Timing.ClientSessionTimeout,
                machine.CommittedConfiguration,
                () => Volatile.Read(ref _durableLogIndex),
                () => Volatile.Read(ref _holdsSnapshots),
                snapshot => Post(new CompactLog(snapshot))),
            error => Enqueue(new ApplierFailed(error)),
            split,
            decision => Enqueue(decision));
        _dispatcher = new EventDispatcher(settings.LoggerFactory.CreateLogger<EventDispatcher>());
        _writer = new StorageWriter(settings.Storage, OnWriteCompleted, _snapshots);
        _tombstones = machine.CommittedConfiguration.Tombstones;
        _timer = _time.CreateTimer(static state => ((RaftNode)state!).Post(Tick.Instance), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _discovery = new DiscoveryTable(_time, settings.LoggerFactory.CreateLogger("RaftMq.Discovery"));
        _discoveryInterval = settings.Timing.DiscoveryHeartbeatInterval;
        _discoveryTimer = _time.CreateTimer(static state => ((RaftNode)state!).Enqueue(DiscoveryTick.Instance), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _startedAt = _time.GetUtcNow();
        _ownLeaderSeen = _startedAt.UtcTicks;
        _metadata = settings.Metadata;
        if (configuration is null && settings.Bootstrap is BootstrapMode.ExpectInitialMembersMode expect)
        {
            _handshake = new BootstrapHandshake(
                machine.Self,
                expect.Count,
                state.BootstrapLock,
                settings.Timing.BootstrapPeerExpiry,
                settings.Timing.BootstrapListeningWindow,
                settings.Timing.BootstrapTimeout,
                _startedAt);
            _bootstrapping = 1;
        }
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
    public bool IsLeader => Role == RaftRole.Leader;

    /// <inheritdoc/>
    public event EventHandler<LeaderChangedEventArgs>? LeaderChanged;

    /// <inheritdoc/>
    public event EventHandler<RoleChangedEventArgs>? RoleChanged;

    /// <summary>
    /// Gets the index of the last entry applied to the state machine.
    /// </summary>
    internal long AppliedIndex => _applier.AppliedIndex;

    /// <summary>
    /// Gets the index of the last entry in the node's log, durable or not.
    /// </summary>
    internal long LastLogIndex => Volatile.Read(ref _lastLogIndex);

    /// <summary>
    /// Gets the tags every metric of this node carries: its cluster and id.
    /// </summary>
    internal KeyValuePair<string, object?>[] MetricTags { get; }

    /// <summary>
    /// Gets the index of the last entry the node's snapshot covers, which its log starts after.
    /// </summary>
    internal long LogBaseIndex => Volatile.Read(ref _logBaseIndex);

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
            node._metrics.Track(node);
            var context = new TransportContext(settings.ClusterName, node.Id, node.OnMessageAsync);
            await settings.Transport.StartAsync(context, cancellationToken).ConfigureAwait(false);
            node._loop = Task.Run(node.RunAsync, CancellationToken.None);
            node.StartDiscovery();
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

    /// <inheritdoc/>
    public Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken = default) =>
        CheckProposal(command, cancellationToken) ?? ProposeAsync(command, _client.Begin(), cancellationToken);

    /// <inheritdoc/>
    public Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, ProposalId proposalId, CancellationToken cancellationToken)
    {
        if (CheckProposal(command, cancellationToken) is { } early)
        {
            return early;
        }

        if (!_client.TryRetry(proposalId, out var header))
        {
            return Task.FromException<ReadOnlyMemory<byte>>(new ProposalOutcomeUnknownException(
                $"Proposal {proposalId} is settled: its call returned an outcome, or its retry window of {_retryWindow} passed. It can no longer be retried safely, and may or may not be applied."));
        }

        return ProposeAsync(command, header, cancellationToken);
    }

    /// <summary>
    /// Fails a proposal that cannot start: too large, already cancelled, or on a node that cannot
    /// take it. Returns <see langword="null"/> if it can start.
    /// </summary>
    private Task<ReadOnlyMemory<byte>>? CheckProposal(ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
    {
        if (!FitsOneBatch(command.Length))
        {
            throw new ArgumentException(
                $"The command of {command.Length} bytes does not fit in one replication batch of {_maxBatchBytes} bytes.",
                nameof(command));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<ReadOnlyMemory<byte>>(cancellationToken);
        }

        if (IsRemoved)
        {
            return Task.FromException<ReadOnlyMemory<byte>>(Stopped());
        }

        if (Volatile.Read(ref _status).Status is { Role: not RaftRole.Leader } status
            && (!_forwardProposals || status.Leader is null))
        {
            return Task.FromException<ReadOnlyMemory<byte>>(NotLeader(status.Leader));
        }

        return null;
    }

    /// <summary>
    /// Starts one attempt of a proposal: hands it to the loop, and ends the attempt with the
    /// client once the caller has its outcome.
    /// </summary>
    private Task<ReadOnlyMemory<byte>> ProposeAsync(ReadOnlyMemory<byte> command, ProposalHeader header, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var activity = StartProposalActivity(RaftTelemetry.ProposeActivity, ActivityKind.Internal, header.Id, command.Length, root: false);
        var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new ProposeRequest(command.ToArray(), completion, header, activity)))
        {
            // Never proposed, so this attempt's outcome is known.
            _client.End(header.Id.Sequence, outcomeKnown: true);
            var stopped = Stopped();
            RaftTelemetry.Stop(activity, RaftTelemetry.Outcome(stopped), stopped);
            return Task.FromException<ReadOnlyMemory<byte>>(stopped);
        }

        return OutcomeAsync(completion.Task, header.Id, started, activity, cancellationToken);
    }

    /// <summary>
    /// Starts the activity that traces a proposal, if anyone listens.
    /// </summary>
    private Activity? StartProposalActivity(string name, ActivityKind kind, ProposalId id, int commandLength, bool root)
    {
        var activity = RaftTelemetry.StartDetached(name, kind, root);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("raftmq.cluster", _clusterName);
            activity.SetTag("raftmq.node", Id.ToString());
            activity.SetTag("raftmq.proposal.id", id.ToString());
            activity.SetTag("raftmq.command.size", commandLength);
        }

        return activity;
    }

    /// <inheritdoc/>
    public async Task ReadBarrierAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new ReadBarrierRequest(Guid.NewGuid(), completion)))
        {
            throw Stopped();
        }

        var index = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _applier.WaitForAppliedAsync(index).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw Stopped();
        }
    }

    /// <inheritdoc/>
    public async Task<RaftLogPage> ReadLogAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fromIndex, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<LogSlice>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new LogReadRequest(fromIndex, maxCount, completion)))
        {
            throw Stopped();
        }

        // The loop only copies the entries; decoding them happens here, off the loop.
        var slice = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var entries = new RaftLogPageEntry[slice.Entries.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = Describe(slice.Entries[i]);
        }

        return new RaftLogPage(slice.BaseIndex, slice.BaseTerm, slice.LastIndex, slice.CommitIndex, entries);
    }

    /// <summary>
    /// Decodes what the engine adds to an entry: the proposal header of a command, or the
    /// configuration of a configuration entry.
    /// </summary>
    private static RaftLogPageEntry Describe(LogEntry entry)
    {
        switch (entry.Kind)
        {
            case LogEntryKind.Command when ProposalHeader.TryRead(entry.Payload, out var header, out var command):
                return new RaftLogPageEntry(new LogEntry(entry.Index, entry.Term, entry.Kind, entry.Timestamp, command), header.Id, null);
            case LogEntryKind.Configuration when ConfigurationPayload.TryDecode(entry.Payload.Span, out var configuration):
                return new RaftLogPageEntry(entry, null, configuration);
            default:
                return new RaftLogPageEntry(entry, null, null);
        }
    }

    /// <summary>
    /// Copies up to <paramref name="request"/>'s count of entries from the loop's log. Call only on the loop.
    /// </summary>
    private LogSlice SliceLog(LogReadRequest request)
    {
        var log = _machine.Log;
        var from = Math.Max(request.FromIndex, log.FirstIndex);
        var count = (int)Math.Clamp(log.LastIndex - from + 1, 0, request.MaxCount);
        var entries = new LogEntry[count];
        for (var i = 0; i < count; i++)
        {
            entries[i] = log[from + i];
        }

        return new LogSlice(log.BaseIndex, log.BaseTerm, log.LastIndex, _machine.CommitIndex, entries);
    }

    /// <inheritdoc/>
    public RaftNodeStatus GetStatus()
    {
        var status = Volatile.Read(ref _status).Status;
        return new RaftNodeStatus(
            Id,
            status.Role,
            status.Term,
            status.Leader,
            Configuration,
            Volatile.Read(ref _lastLogIndex),
            CommitIndex,
            AppliedIndex,
            SplitBootstrapIncarnations(status.Role))
        {
            IsDegraded = Volatile.Read(ref _degraded),
        };
    }

    /// <summary>
    /// Hands leadership to another voter (dissertation §3.10), for graceful leave. While the
    /// transfer runs, proposals (local and forwarded) wait; when it ends they are handled as on
    /// any follower (forwarded to the new leader, or failed with <see cref="NotLeaderException"/>),
    /// or proposed as usual if this node is still the leader.
    /// </summary>
    /// <param name="target">The voter to hand leadership to, or <see langword="null"/> for the most up-to-date one.</param>
    /// <param name="cancellationToken">Stops waiting. The transfer goes on.</param>
    /// <returns>
    /// Whether this node is no longer the leader when the transfer ends: <see langword="true"/> at
    /// once on a node that is not the leader, <see langword="false"/> when there is no voter to hand
    /// over to or the transfer did not finish within the shortest election timeout.
    /// </returns>
    internal Task<bool> TransferLeadershipAsync(NodeId? target = null, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new TransferRequest(target, completion)))
        {
            return Task.FromException<bool>(Stopped());
        }

        return completion.Task.WaitAsync(cancellationToken);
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
        await _discoveryTimer.DisposeAsync().ConfigureAwait(false);
        FailQueuedProposals();
        FailReads();
        FailAllForwards();
        FailMembershipWaiters();
        FinishLeaveWaiters();
        await _applier.DisposeAsync().ConfigureAwait(false);
        _dispatcher.Stop();

        await _writer.DisposeAsync().ConfigureAwait(false);
        await DisposeQuietlyAsync(_storage).ConfigureAwait(false);
        _snapshots.Dispose();
        _metrics.Untrack(this);
        _stopping.Dispose();
    }

    /// <summary>
    /// The cluster incarnation of a first configuration: a hash of its voters, so that every node
    /// given the same voters computes the same value.
    /// </summary>
    internal static string IncarnationOf(ClusterConfiguration configuration) =>
        BootstrapHandshake.IncarnationOf(configuration.Voters);

    private static async Task<RaftNode> CreateAsync(RaftNodeSettings settings, CancellationToken ct)
    {
        var storage = settings.Storage;
        var state = await storage.LoadAsync(ct).ConfigureAwait(false);
        var self = ChooseId(settings, state);

        // Without a stored configuration, a node bootstrapping with the handshake starts with none:
        // it discovers until it commits or joins one.
        var persisted = state.Configuration;
        if (persisted is null && (settings.StaticConfiguration ?? Bootstrap(settings.Bootstrap, self)) is { } formed)
        {
            persisted = new PersistedConfiguration(IncarnationOf(formed), formed);
            await storage.SaveConfigurationAsync(persisted, ct).ConfigureAwait(false);
        }

        var configuration = persisted?.Configuration ?? ClusterConfiguration.Empty;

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

        // The application's state and the client sessions start from the stored snapshot; the
        // applier applies the committed entries after it.
        var sessions = new ClientSessions(settings.Timing.ClientSessionTimeout);
        var split = SplitBootstrapState.Empty;
        var snapshotBytes = 0L;
        if (state.Snapshot is not null)
        {
            var stream = await storage.OpenSnapshotAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("The storage lists a snapshot but has no snapshot data.");
            await using (stream.ConfigureAwait(false))
            {
                snapshotBytes = stream.CanSeek ? stream.Length : 0;
                sessions = SnapshotFormat.ReadHeader(stream, settings.Timing.ClientSessionTimeout, out split);
                await settings.StateMachine.RestoreSnapshotAsync(stream, ct).ConfigureAwait(false);
            }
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
        return new RaftNode(settings, machine, persisted, state, sessions, split, snapshotBytes);
    }

    /// <summary>
    /// Gets whether <paramref name="state"/> belongs to a node that ran before, so that only that
    /// node's id may use it.
    /// </summary>
    internal static bool HoldsNodeState(RaftStorageState state) =>
        state.CurrentTerm > 0 || state.LastLogIndex > 0 || state.Configuration is not null || state.Snapshot is not null
        || state.BootstrapLock is not null;

    private static NodeId ChooseId(RaftNodeSettings settings, RaftStorageState state)
    {
        if (settings.NodeId is { } configured)
        {
            return configured;
        }

        if (settings.StaticConfiguration is not null)
        {
            throw new InvalidOperationException("A static configuration needs the node's id.");
        }

        if (HoldsNodeState(state))
        {
            throw new InvalidOperationException("The storage holds the state of an earlier node. Set that node's id with WithNodeId.");
        }

        return NodeId.New();
    }

    /// <summary>
    /// Gets the first configuration a bootstrap mode forms at once, or <see langword="null"/> for
    /// the handshake, which forms it later.
    /// </summary>
    private static ClusterConfiguration? Bootstrap(BootstrapMode? mode, NodeId self) => mode switch
    {
        BootstrapMode.ExpectInitialMembersMode => null,
        _ when ReferenceEquals(mode, BootstrapMode.Single) => new ClusterConfiguration([self], [], []),
        _ => throw new InvalidOperationException($"Bootstrap mode {mode?.ToString() ?? "(none)"} is not supported."),
    };

    private static NotLeaderException NotLeader(NodeId? leader) =>
        leader is { } known ? new NotLeaderException(known) : new NotLeaderException();

    /// <summary>
    /// Waits for a proposal's outcome and ends the attempt with the client. The outcome is known
    /// unless the caller gets <see cref="ProposalOutcomeUnknownException"/>, which then always
    /// carries the proposal's id so that the caller can retry with it: an attempt the caller
    /// stopped waiting for counts as unknown even if it applies later, since the caller never saw
    /// its result.
    /// </summary>
    private async Task<ReadOnlyMemory<byte>> OutcomeAsync(
        Task<ReadOnlyMemory<byte>> result,
        ProposalId id,
        long started,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        var known = true;
        Exception? error = null;
        try
        {
            return await result.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && !result.IsCompleted)
        {
            known = false;
            error = new ProposalOutcomeUnknownException(id, ex);
            throw error;
        }
        catch (ProposalOutcomeUnknownException ex)
        {
            known = false;
            error = ex.ProposalId == id ? ex : new ProposalOutcomeUnknownException(id, ex);
            if (ReferenceEquals(error, ex))
            {
                throw;
            }

            throw error;
        }
        catch (Exception ex)
        {
            error = ex;
            throw;
        }
        finally
        {
            _client.End(id.Sequence, known);
            var outcome = RaftTelemetry.Outcome(error);
            if (_metrics.ProposalDuration.Enabled)
            {
                _metrics.ProposalDuration.Record(
                    _time.GetElapsedTime(started).TotalSeconds,
                    new TagList { MetricTags[0], MetricTags[1], { "raftmq.proposal.outcome", outcome } });
            }

            RaftTelemetry.Stop(activity, outcome, error);
        }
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
        if (!_filter.TryAccept(message.Payload, out var envelope, out var rejected))
        {
            CountDropped(null, rejected switch
            {
                InboundEnvelopeFilter.DropReason.VersionMismatch => "version_mismatch",
                InboundEnvelopeFilter.DropReason.ForeignCluster => "foreign_cluster",
                _ => "malformed",
            });
            return default;
        }

        if (envelope.From == Id || (envelope.To is { } to && to != Id))
        {
            return default;
        }

        CountReceived(envelope);

        if (envelope.Body is Leave)
        {
            if (envelope.IsBroadcast)
            {
                OnLeaveHeard(envelope);
            }

            return default;
        }

        if (envelope.Body is Announce or Heartbeat or BootstrapLock)
        {
            if (envelope.IsBroadcast)
            {
                if (envelope.Body is not BootstrapLock)
                {
                    ObserveDiscovery(envelope);
                    OnNodeHeard(envelope);
                    ObserveSplitBootstrap(envelope);
                }

                ObserveBootstrap(envelope);
            }

            return default;
        }

        // Raft messages count only within the node's own incarnation, and not at all while it discovers.
        var incarnation = Volatile.Read(ref _incarnation);
        if (incarnation.Length == 0 || envelope.Incarnation != incarnation)
        {
            CountDropped(envelope.Type, incarnation.Length == 0 ? "discovering" : "other_incarnation");
            return default;
        }

        if (envelope.Body is not (RequestVote or RequestVoteResult or AppendEntries or AppendEntriesResult
            or TimeoutNow or ForwardProposal or ForwardProposalResult or ReadIndex or ReadIndexResult
            or InstallSnapshot or InstallSnapshotResult or Removed)
            || (envelope.Body is Removed && envelope.IsBroadcast))
        {
            return default;
        }

        if (envelope.Body is AppendEntries or InstallSnapshot)
        {
            NoteOwnLeader();
        }

        EnqueueInbound(envelope.Type, ReceivedMessage.FromEnvelope(envelope));
        return default;
    }

    /// <summary>
    /// Queues what a received message asks of the loop, or drops it if <see cref="InboundCapacity"/>
    /// messages already wait. The loop gives the place back when it takes the item.
    /// </summary>
    private void EnqueueInbound(MessageType type, object item)
    {
        if (TryReserveInbound(type) && !Enqueue(item))
        {
            Interlocked.Decrement(ref _queuedMessages);
        }
    }

    /// <summary>
    /// Reserves a place for a received message in the loop's queue, or drops it if
    /// <see cref="InboundCapacity"/> messages already wait.
    /// </summary>
    private bool TryReserveInbound(MessageType type)
    {
        if (Interlocked.Increment(ref _queuedMessages) > InboundCapacity)
        {
            Interlocked.Decrement(ref _queuedMessages);
            Interlocked.Increment(ref _droppedMessages);
            CountDropped(type, "queue_full");
            return false;
        }

        return true;
    }

    private void CountReceived(Envelope envelope)
    {
        if (_metrics.MessagesReceived.Enabled)
        {
            _metrics.MessagesReceived.Add(1, MessageTags(envelope.Type));
        }

        LogMessageReceived(_logger, Id, envelope.Type, envelope.From, envelope.Term);
    }

    private void CountSent(Envelope envelope)
    {
        if (_metrics.MessagesSent.Enabled)
        {
            _metrics.MessagesSent.Add(1, MessageTags(envelope.Type));
        }

        LogMessageSent(_logger, Id, envelope.Type, envelope.To, envelope.Term);
    }

    private void CountDropped(MessageType? type, string reason)
    {
        if (!_metrics.MessagesDropped.Enabled)
        {
            return;
        }

        var tags = new TagList { MetricTags[0], MetricTags[1], { "raftmq.drop.reason", reason } };
        if (type is { } known)
        {
            tags.Add("raftmq.message.type", RaftMetrics.TypeName(known));
        }

        _metrics.MessagesDropped.Add(1, tags);
    }

    private TagList MessageTags(MessageType type) =>
        new() { MetricTags[0], MetricTags[1], { "raftmq.message.type", RaftMetrics.TypeName(type) } };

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
            while (!MustWipe && await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                Volatile.Write(ref _busy, 1);
                while (!MustWipe && reader.TryRead(out var item))
                {
                    Interlocked.Decrement(ref _pendingEvents);
                    await HandleAsync(item, ct).ConfigureAwait(false);
                }

                ScheduleTick();
                Volatile.Write(ref _busy, 0);
            }

            if (MustWipe)
            {
                await StopRemovedAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            LogLoopFailed(_logger, ex, Id);
            _events.Writer.TryComplete();
            Publish(new RaftStatus(RaftRole.Follower, _machine.CurrentTerm, null));
            FailQueuedProposals();
            FailReads();
            FailAllForwards();
            FailMembershipWaiters();
            FinishLeaveWaiters();
            await DisposeQuietlyAsync(_transport).ConfigureAwait(false);
            await _applier.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask HandleAsync(object item, CancellationToken ct)
    {
        switch (item)
        {
            case ReceivedMessage { Body: ForwardProposal or ForwardProposalResult } message:
                Interlocked.Decrement(ref _queuedMessages);
                await OnForwardingMessageAsync(message, ct).ConfigureAwait(false);
                break;
            case ReceivedMessage message:
                Interlocked.Decrement(ref _queuedMessages);
                await StepAsync(message, ct).ConfigureAwait(false);
                break;
            case BootstrapMessage message:
                Interlocked.Decrement(ref _queuedMessages);
                OnBootstrapMessage(message.Envelope);
                break;
            case NodeHeard or LeaveHeard:
                Interlocked.Decrement(ref _queuedMessages);
                await StepAsync((RaftInput)item, ct).ConfigureAwait(false);
                break;
            case RaftInput input:
                await StepAsync(input, ct).ConfigureAwait(false);
                break;
            case ProposeRequest request:
                await ProposeAsync(request, ct).ConfigureAwait(false);
                break;
            case LogReadRequest request:
                request.Completion.TrySetResult(SliceLog(request));
                break;
            case ReadBarrierRequest request:
                _reads[request.RequestId] = request.Completion;
                await StepAsync(new ReadRequest(request.RequestId), ct).ConfigureAwait(false);
                break;
            case DiscoveryTick:
                TickBootstrap();
                await BroadcastDiscoveryAsync(ct).ConfigureAwait(false);
                await BroadcastLeaveAsync(ct).ConfigureAwait(false);
                break;
            case TransferRequest request:
                await TransferLeadershipAsync(request, ct).ConfigureAwait(false);
                break;
            case MembershipRequest request:
                await ChangeMembershipAsync(request, ct).ConfigureAwait(false);
                break;
            case LeaveRequest request:
                await StartLeaveAsync(request, ct).ConfigureAwait(false);
                break;
            case ForwardReply reply:
                await ReplyAsync(reply, ct).ConfigureAwait(false);
                break;
            case ForwardExpired expired:
                ExpireForward(expired.Id);
                break;
            case WriteCompleted { Error: { } error }:
                throw new InvalidOperationException("A storage write failed, so the node stopped.", error);
            case OtherClusterHeard heard:
                Interlocked.Decrement(ref _queuedMessages);
                await OnOtherClusterHeardAsync(heard, ct).ConfigureAwait(false);
                break;
            case DissolveDecision decision:
                OnDissolveDecided(decision);
                break;
            case ApplierFailed failed:
                throw new InvalidOperationException("Applying committed entries failed, so the node stopped.", failed.Error);
            case WriteCompleted { Write: var write }:
                _durableWrite = write.Sequence;
                TrackDurableLog(write);
                await SendReleasedAsync(ct).ConfigureAwait(false);
                await SendHeldDiscoveryAsync(ct).ConfigureAwait(false);
                await OnBootstrapWriteCompletedAsync(write, ct).ConfigureAwait(false);
                if (write.Log is { Entries: [.., var last] })
                {
                    await StepAsync(new LogPersisted(last.Index, last.Term), ct).ConfigureAwait(false);
                }

                break;
        }

        if (_machine.TransferTarget is null && _transferWaiters.Count > 0)
        {
            EndTransfer();
        }

        if (!ProposalsPaused && _pausedProposals.Count > 0 && !MustWipe)
        {
            await ResumeProposalsAsync(ct).ConfigureAwait(false);
        }
    }

    private async ValueTask TransferLeadershipAsync(TransferRequest request, CancellationToken ct)
    {
        if (_machine.Role != RaftRole.Leader)
        {
            request.Completion.TrySetResult(true);
            return;
        }

        // A request during a transfer waits for the one in progress.
        _transferWaiters.Add(request.Completion);
        if (_machine.TransferTarget is null)
        {
            await StepAsync(new TransferLeadership(request.Target), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells the transfer's callers how it ended.
    /// </summary>
    private void EndTransfer()
    {
        var handedOver = _machine.Role != RaftRole.Leader;
        foreach (var waiter in _transferWaiters)
        {
            waiter.TrySetResult(handedOver);
        }

        _transferWaiters.Clear();
    }

    /// <summary>
    /// Lets the proposals that waited for a transfer or a Dissolve decision go on.
    /// </summary>
    private async ValueTask ResumeProposalsAsync(CancellationToken ct)
    {
        // One at a time, so that if the loop fails the rest are still listed and fail with it.
        while (_pausedProposals.Count > 0)
        {
            var request = _pausedProposals[0];
            _pausedProposals.RemoveAt(0);
            await ProposeAsync(request, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask ProposeAsync(ProposeRequest request, CancellationToken ct)
    {
        if (_machine.Role != RaftRole.Leader)
        {
            if (_forwardProposals && _machine.Leader is { } leader)
            {
                await ForwardAsync(request, leader, ct).ConfigureAwait(false);
            }
            else
            {
                request.Completion.TrySetException(NotLeader(_machine.Leader));
            }

            return;
        }

        // Proposals wait while leadership is handed over (dissertation §3.10), and while the
        // leader decides whether its cluster dissolves after a split bootstrap.
        if (ProposalsPaused)
        {
            _pausedProposals.Add(request);
            return;
        }

        try
        {
            var payload = request.Header.Prepend(request.Command.Span);
            await StepAsync(new Propose(LogEntryKind.Command, payload), ct, request.Completion, request.Activity).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The loop stops on this error; the request is neither queued nor registered any more.
            request.Completion.TrySetException(new ProposalOutcomeUnknownException("The node stopped while proposing the command: it may or may not be applied.", ex));
            throw;
        }
    }

    private async ValueTask StepAsync(RaftInput input, CancellationToken ct, TaskCompletionSource<ReadOnlyMemory<byte>>? proposal = null, Activity? activity = null)
    {
        var now = _time.GetUtcNow();
        var result = _machine.Step(input, now);
        Volatile.Write(ref _logBaseIndex, _machine.Log.BaseIndex);

        // A leader steps at least once per heartbeat, so a hold that times out ends soon enough.
        Volatile.Write(ref _holdsSnapshots, _machine.HoldsSnapshots(now));
        if (proposal is not null && result.Log is not { Entries.Length: > 0 })
        {
            // The machine appended nothing, which a leader never does; fail rather than hang.
            proposal.TrySetException(NotLeader(_machine.Leader));
            proposal = null;
        }

        if (result.IsEmpty)
        {
            return;
        }

        if (result.Persist is not null || result.Log is not null || result.InstallSnapshot is not null)
        {
            var sequence = ++_lastWrite;
            if (result.Persist is not null)
            {
                _lastTermAndVoteWrite = sequence;
            }

            // A snapshot from the leader replaces log entries, so it counts as a log write.
            if (result.Log is not null || result.InstallSnapshot is not null)
            {
                _lastLogWrite = sequence;
            }

            _writer.Enqueue(new StorageWrite(sequence, result.Persist, result.Log, result.InstallSnapshot));

            // Stored entries from a truncation or a snapshot's end on are about to be replaced: the
            // applier must not snapshot them, although storage still holds the old ones.
            var floor = Math.Min(
                result.Log?.TruncateFrom ?? long.MaxValue,
                result.InstallSnapshot is { } replacing ? replacing.Metadata.LastIncludedIndex + 1 : long.MaxValue);
            if (floor != long.MaxValue)
            {
                _pendingReplacements.Add((sequence, floor));
                UpdateDurableLogIndex();
            }
        }

        if (result.InstallSnapshot is { } install)
        {
            // Entries the snapshot covers are not applied; proposals the replaced log held never commit here.
            var index = install.Metadata.LastIncludedIndex;
            _applier.Restore(install);
            _applier.Truncated(_machine.Log.LastIndex + 1);
            UntraceFrom(_machine.Log.LastIndex + 1);
            _handedToApplier = Math.Max(_handedToApplier, index);
            Volatile.Write(ref _lastLogIndex, _machine.Log.LastIndex);
        }

        if (result.Log is { } log)
        {
            if (log.TruncateFrom is { } truncateFrom)
            {
                _applier.Truncated(truncateFrom);
                UntraceFrom(truncateFrom);
            }

            Volatile.Write(ref _lastLogIndex, _machine.Log.LastIndex);
        }

        if (proposal is not null)
        {
            // A leader's proposal appends exactly one entry, which cannot commit before this.
            var entry = result.Log!.Entries[^1];
            _applier.Register(entry.Index, entry.Term, proposal);
            if (activity is not null)
            {
                activity.AddEvent(new ActivityEvent("raftmq.appended", tags: new ActivityTagsCollection
                {
                    { "raftmq.log.index", entry.Index },
                    { "raftmq.term", entry.Term },
                }));
                _tracedProposals.Add((entry.Index, activity));
            }
        }

        if (result.StatusChanged is { } status)
        {
            Publish(status);
            FailStaleForwards(status.Leader, status.Term);
            LogStatusChanged(_logger, Id, status.Role, status.Term, status.Leader);
            if (status.Role == RaftRole.Candidate)
            {
                _metrics.Elections.Add(1, MetricTags[0], MetricTags[1]);
            }
        }

        foreach (var read in result.Reads)
        {
            if (_reads.Remove(read.RequestId, out var completion))
            {
                if (read.Index is { } index)
                {
                    completion.TrySetResult(index);
                }
                else
                {
                    completion.TrySetException(NotLeader(_machine.Leader));
                }
            }
        }

        if (result.CommitIndex is not null || result.InstallSnapshot is not null)
        {
            Volatile.Write(ref _tombstones, _machine.CommittedConfiguration.Tombstones);
        }

        if (result.CommitIndex is { } commit)
        {
            Volatile.Write(ref _commitIndex, commit);
            TraceCommitted(commit);
            for (var index = _handedToApplier + 1; index <= commit; index++)
            {
                _applier.Enqueue(_machine.Log[index]);
            }

            _handedToApplier = Math.Max(_handedToApplier, commit);
        }

        TrackConfiguration();

        foreach (var message in result.Messages)
        {
            await DispatchAsync(message, ct).ConfigureAwait(false);
        }

        foreach (var request in result.SnapshotChunks)
        {
            await SendSnapshotChunkAsync(request, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks the traced proposals up to <paramref name="commit"/> as committed.
    /// </summary>
    private void TraceCommitted(long commit)
    {
        var count = 0;
        foreach (var (index, activity) in _tracedProposals)
        {
            if (index > commit)
            {
                break;
            }

            activity.AddEvent(new ActivityEvent("raftmq.committed"));
            count++;
        }

        _tracedProposals.RemoveRange(0, count);
    }

    /// <summary>
    /// Forgets the traced proposals whose entries, from <paramref name="index"/> on, were removed from the log.
    /// </summary>
    private void UntraceFrom(long index) => _tracedProposals.RemoveAll(p => p.Index >= index);

    /// <summary>
    /// Reads a chunk of the stored snapshot and sends it. A chunk that cannot be read now (a newer
    /// snapshot is being stored, or the read failed) is skipped; the leader asks for it again
    /// after a heartbeat round without an answer.
    /// </summary>
    private async ValueTask SendSnapshotChunkAsync(SnapshotChunkRequest request, CancellationToken ct)
    {
        SnapshotChunk? chunk;
        try
        {
            chunk = await _snapshots.TryReadChunkAsync(request.Snapshot, request.Offset, _snapshotChunkBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogSnapshotReadFailed(_logger, ex, request.Snapshot.LastIncludedIndex, request.To);
            return;
        }

        if (chunk is { } read)
        {
            var snapshot = request.Snapshot;
            var body = new InstallSnapshot(snapshot.LastIncludedIndex, snapshot.LastIncludedTerm, snapshot.Configuration, request.Offset, read.Data, read.Done);
            await DispatchAsync(new OutboundMessage(request.To, request.Term, body), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tracks how far the stored log reaches, for the applier, which snapshots only entries the
    /// log has stored. After a snapshot from the leader it says the snapshot's last index, which
    /// may be less than stored: being low only delays the next snapshot. Entries a queued write
    /// will truncate or replace do not count, since the applier may hold their replacements.
    /// </summary>
    private void TrackDurableLog(StorageWrite write)
    {
        var durable = _storedLogIndex;
        if (write.Snapshot is { } snapshot)
        {
            durable = snapshot.Metadata.LastIncludedIndex;
        }

        if (write.Log is { } log)
        {
            if (log.TruncateFrom is { } from)
            {
                durable = Math.Min(durable, from - 1);
            }

            if (log.Entries is [.., var last])
            {
                durable = last.Index;
            }
        }

        _storedLogIndex = durable;
        _pendingReplacements.RemoveAll(p => p.Sequence <= write.Sequence);
        UpdateDurableLogIndex();
    }

    private void UpdateDurableLogIndex()
    {
        var durable = _storedLogIndex;
        foreach (var (_, floor) in _pendingReplacements)
        {
            durable = Math.Min(durable, floor - 1);
        }

        Volatile.Write(ref _durableLogIndex, durable);
    }

    /// <summary>
    /// Sends a message now, or holds it until the storage writes it depends on are complete.
    /// </summary>
    private async ValueTask DispatchAsync(OutboundMessage message, CancellationToken ct)
    {
        var required = message.Body is AppendEntriesResult or InstallSnapshotResult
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

    private bool FitsOneBatch(int commandLength) =>
        LogEntrySize.Overhead + LogEntrySize.PayloadBound(ProposalHeader.Size + commandLength) <= _maxBatchBytes;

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
            CountSent(envelope);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Raft tolerates a lost message; the transport reports its own trouble.
            LogSendFailed(_logger, ex, envelope.Type, message.To);
            CountDropped(envelope.Type, "send_failed");
        }
    }

    /// <summary>
    /// Publishes the node's status and raises the events for what changed.
    /// </summary>
    private void Publish(RaftStatus status)
    {
        var previous = Volatile.Read(ref _status).Status;
        Volatile.Write(ref _status, new StatusBox(status));
        if (previous.Role != status.Role)
        {
            var args = new RoleChangedEventArgs(previous.Role, status.Role, status.Term);
            _dispatcher.Raise(() => RoleChanged?.Invoke(this, args));
        }

        if (previous.Leader != status.Leader)
        {
            var args = new LeaderChangedEventArgs(previous.Leader, status.Leader, status.Term);
            _dispatcher.Raise(() => LeaderChanged?.Invoke(this, args));
        }
    }

    /// <summary>
    /// Fails the proposals and transfers the stopped loop will never finish. Call only once the
    /// loop has stopped.
    /// </summary>
    private void FailQueuedProposals()
    {
        foreach (var request in _pausedProposals)
        {
            request.Completion.TrySetException(Stopped());
        }

        foreach (var waiter in _transferWaiters)
        {
            waiter.TrySetException(Stopped());
        }

        _pausedProposals.Clear();
        _transferWaiters.Clear();

        while (_events.Reader.TryRead(out var item))
        {
            Interlocked.Decrement(ref _pendingEvents);
            if (item is ProposeRequest request)
            {
                request.Completion.TrySetException(Stopped());
            }
            else if (item is ReadBarrierRequest read)
            {
                read.Completion.TrySetException(Stopped());
            }
            else if (item is LogReadRequest logRead)
            {
                logRead.Completion.TrySetException(Stopped());
            }
            else if (item is TransferRequest transfer)
            {
                transfer.Completion.TrySetException(Stopped());
            }
            else if (item is MembershipRequest membership)
            {
                membership.Completion.TrySetException(Stopped());
            }
            else if (item is LeaveRequest leave)
            {
                _leaveWaiters.Add(leave.Completion);
            }
        }
    }

    /// <summary>
    /// Fails the reads still waiting for their index. Call only once the loop has stopped.
    /// </summary>
    private void FailReads()
    {
        foreach (var completion in _reads.Values)
        {
            completion.TrySetException(Stopped());
        }

        _reads.Clear();
    }

    private Exception Stopped() => Volatile.Read(ref _disposed) != 0
        ? new ObjectDisposedException(nameof(RaftNode))
        : Volatile.Read(ref _removed) != 0
            ? new InvalidOperationException(_abandoned ? AbandonedMessage : _dissolved ? DissolvedMessage : _leftUnjoined ? LeftUnjoinedMessage : RemovedMessage)
            : new InvalidOperationException("The node stopped after a failure.");

    private void ScheduleTick()
    {
        if (MustWipe)
        {
            return;
        }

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

    [LoggerMessage(EventId = 2004, Level = LogLevel.Warning, Message = "Reading snapshot {Index} to send to {Recipient} failed.")]
    private static partial void LogSnapshotReadFailed(ILogger logger, Exception exception, long index, NodeId recipient);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Trace, Message = "Node {Node} sent {Type} to {Recipient} in term {Term}.")]
    private static partial void LogMessageSent(ILogger logger, NodeId node, MessageType type, NodeId? recipient, long term);

    [LoggerMessage(EventId = 2007, Level = LogLevel.Trace, Message = "Node {Node} received {Type} from {Sender} in term {Term}.")]
    private static partial void LogMessageReceived(ILogger logger, NodeId node, MessageType type, NodeId sender, long term);

    private sealed record StatusBox(RaftStatus Status);

    private sealed record WriteCompleted(StorageWrite Write, Exception? Error);

    private sealed record ApplierFailed(Exception Error);

    private sealed record ReadBarrierRequest(Guid RequestId, TaskCompletionSource<long> Completion);

    private sealed record LogReadRequest(long FromIndex, int MaxCount, TaskCompletionSource<LogSlice> Completion);

    private sealed record LogSlice(long BaseIndex, long BaseTerm, long LastIndex, long CommitIndex, IReadOnlyList<LogEntry> Entries);

    /// <summary>
    /// A proposal for the loop, with its id and floor: an attempt of a local proposal, or one another
    /// node forwarded that waited for a leadership transfer.
    /// </summary>
    private sealed record ProposeRequest(ReadOnlyMemory<byte> Command, TaskCompletionSource<ReadOnlyMemory<byte>> Completion, ProposalHeader Header, Activity? Activity = null);

    private sealed record TransferRequest(NodeId? Target, TaskCompletionSource<bool> Completion);
}
