using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace RaftMq.Transport.RabbitMQ;

/// <summary>
/// An <see cref="ITransport"/> that carries messages through a RabbitMQ broker.
/// </summary>
/// <remarks>
/// <para>
/// Per cluster the transport uses a direct exchange <c>raftmq.{cluster}.rpc</c> for point-to-point
/// messages (routing key = node id) and a fanout exchange <c>raftmq.{cluster}.control</c> for
/// broadcasts. Both are non-durable. Each node reads one inbox queue,
/// <c>raftmq.{cluster}.node.{nodeId}</c>: non-durable, exclusive, auto-delete, with
/// <c>x-message-ttl</c> set to <see cref="RabbitMqTransportOptions.MessageTtl"/>, and bound to both
/// exchanges.
/// </para>
/// <para>
/// A node holds one connection with two channels, one to publish and one to consume. Messages are
/// published without publisher confirms and without <c>mandatory</c>: Raft tolerates lost messages
/// and resends what matters. The inbox is consumed with manual acks and a prefetch of
/// <see cref="RabbitMqTransportOptions.PrefetchCount"/>, and every message is acked, in batches of up
/// to a quarter of the prefetch, once <see cref="TransportContext.OnMessage"/> has handled it (or it
/// was dropped), so a node that falls
/// behind leaves the rest in the broker, where <see cref="RabbitMqTransportOptions.MessageTtl"/>
/// discards stale ones, instead of buffering them in memory. An incoming message larger than
/// <see cref="MaxMessageSize"/> is dropped before it is copied. Because the inbox is exclusive, a second
/// process that starts with a node id that is already live fails to declare it, and
/// <see cref="StartAsync"/> throws <see cref="InvalidOperationException"/>.
/// </para>
/// <para>
/// A transport is started once. If the connection or one of its channels is lost after
/// <see cref="StartAsync"/> succeeded, the transport reports <see cref="TransportState.Reconnecting"/>,
/// closes what is left of the connection and reconnects with exponential backoff and jitter
/// (<see cref="RabbitMqTransportOptions.ReconnectInitialDelay"/>,
/// <see cref="RabbitMqTransportOptions.ReconnectMaxDelay"/>) until it succeeds or is disposed. Each
/// attempt declares the whole topology again, inbox included, and reports
/// <see cref="TransportState.Connected"/> once the inbox is consumed again. If another connection
/// still holds the inbox (the broker has not yet noticed the old connection is gone, or another process
/// took the node id meanwhile), the attempt fails and the transport keeps retrying, so two processes
/// never both receive one node's traffic. Messages that arrive while the inbox does not exist are lost,
/// which Raft tolerates.
/// </para>
/// <para>
/// Sends never wait for the broker: while the transport is not connected, or while the broker blocks
/// publishers (<c>connection.blocked</c>, for example on a memory alarm), a send is dropped and counted
/// in <see cref="DroppedMessageCount"/> and in the <see cref="MeterName"/> meter.
/// </para>
/// <para>
/// <see cref="DisposeAsync"/> stops reconnecting, deletes the inbox, which frees the node id at once,
/// closes the connection and reports <see cref="TransportState.Faulted"/>. Do not dispose the transport
/// from inside <see cref="TransportContext.OnMessage"/>.
/// </para>
/// </remarks>
public sealed partial class RabbitMqTransport : ITransport
{
    /// <summary>
    /// The name of the <see cref="Meter"/> the transport reports to. Its counter
    /// <c>raftmq.transport.rabbitmq.dropped_messages</c> counts messages the transport dropped, with
    /// the tag <c>reason</c>: <c>disconnected</c>, <c>blocked</c>, <c>oversized</c> or
    /// <c>publish_failed</c> for outgoing messages, and <c>oversized_inbound</c> for incoming ones.
    /// </summary>
    public const string MeterName = "RaftMq.Transport.RabbitMQ";

    // AMQP reply code a broker sends when another connection holds an exclusive queue.
    private const ushort ResourceLocked = 405;

    // At most one warning per this many milliseconds for dropped oversized incoming messages; the
    // others are logged at Debug, so a misconfigured peer that retries does not flood the log.
    private const long OversizedInboundWarningIntervalMs = 60_000;

    // How long closing a session waits for the broker to delete the inbox before it closes anyway.
    private static readonly TimeSpan s_inboxDeleteTimeout = TimeSpan.FromSeconds(5);

    private static readonly Meter s_meter = new(MeterName);
    private static readonly Counter<long> s_droppedMessages = s_meter.CreateCounter<long>(
        "raftmq.transport.rabbitmq.dropped_messages",
        unit: "{message}",
        description: "Messages the RabbitMQ transport dropped: outgoing ones it did not send, and incoming ones larger than MaxMessageSize.");

    // Set while the supervisor runs a StateChanged handler, so DisposeAsync called from that handler
    // does not wait for the supervisor and deadlock.
    private static readonly AsyncLocal<bool> s_inSupervisor = new();

    private readonly RabbitMqTransportOptions _options;
    private readonly ILogger _logger;
    private readonly int _ackBatch;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly SemaphoreSlim _sessionLost = new(0, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly BasicProperties _publishProperties = new() { DeliveryMode = DeliveryModes.Transient };
    private TransportContext? _context;
    private string _rpcExchange = string.Empty;
    private string _controlExchange = string.Empty;
    private Session? _session;
    private Session? _lostSession;
    private string _lostReason = string.Empty;
    private Task? _supervisor;
    private bool _starting;
    private bool _started;
    private bool _disposed;
    private long _droppedMessageCount;
    private long _nextOversizedInboundWarning;
    private volatile TransportState _state;

    /// <summary>
    /// Creates a transport that does not log.
    /// </summary>
    /// <param name="options">The broker connection and inbox settings. They are copied.</param>
    /// <exception cref="ArgumentException">A setting is missing or out of range.</exception>
    public RabbitMqTransport(RabbitMqTransportOptions options)
        : this(options, NullLogger<RabbitMqTransport>.Instance)
    {
    }

    /// <summary>
    /// Creates a transport.
    /// </summary>
    /// <param name="options">The broker connection and inbox settings. They are copied.</param>
    /// <param name="logger">Receives connection events and dropped messages.</param>
    /// <exception cref="ArgumentException">A setting is missing or out of range.</exception>
    public RabbitMqTransport(RabbitMqTransportOptions options, ILogger<RabbitMqTransport> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        options.Validate();
        _options = new RabbitMqTransportOptions
        {
            ConnectionString = options.ConnectionString,
            MessageTtl = options.MessageTtl,
            MaxMessageSize = options.MaxMessageSize,
            PrefetchCount = options.PrefetchCount,
            ReconnectInitialDelay = options.ReconnectInitialDelay,
            ReconnectMaxDelay = options.ReconnectMaxDelay,
        };
        _logger = logger;
        _ackBatch = Math.Max(1, _options.PrefetchCount / 4);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The transport raises the event from a background task, one call at a time, in the order the
    /// state changes.
    /// </remarks>
    public event EventHandler<TransportState>? StateChanged;

    /// <inheritdoc />
    public int MaxMessageSize => _options.MaxMessageSize;

    /// <inheritdoc />
    public TransportState State => _state;

    /// <summary>
    /// Gets how many messages this transport dropped: outgoing ones it did not send (while it was not
    /// connected, while the broker blocked publishers, because they were larger than
    /// <see cref="MaxMessageSize"/>, or because publishing failed), and incoming ones larger than
    /// <see cref="MaxMessageSize"/>.
    /// </summary>
    public long DroppedMessageCount => Interlocked.Read(ref _droppedMessageCount);

    /// <inheritdoc />
    /// <remarks>
    /// If the first connection fails, this method throws and the transport does not retry; it retries
    /// only connections lost after a successful start.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The cluster name is empty or too long for a RabbitMQ queue name, or the node id is the all-zero value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The transport is already started, or another connection holds this node's inbox.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The transport was disposed.</exception>
    /// <exception cref="BrokerUnreachableException">The broker cannot be reached.</exception>
    public async Task StartAsync(TransportContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(context.ClusterName, nameof(context));
        ArgumentNullException.ThrowIfNull(context.OnMessage, nameof(context));
        if (context.Self == default)
        {
            throw new ArgumentException("The node id must not be the all-zero value.", nameof(context));
        }

        RabbitMqTopology.ValidateClusterName(context.ClusterName, nameof(context));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_starting || _started)
            {
                throw new InvalidOperationException("The transport is already started.");
            }

            _starting = true;
            _context = context;
            _rpcExchange = RabbitMqTopology.RpcExchange(context.ClusterName);
            _controlExchange = RabbitMqTopology.ControlExchange(context.ClusterName);
        }

        Session session;
        try
        {
            session = await ConnectAsync(context, ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                _starting = false;
            }

            throw;
        }

        bool disposedMeanwhile;
        lock (_gate)
        {
            disposedMeanwhile = _disposed;
            _starting = false;
            _started = true;
            if (!disposedMeanwhile)
            {
                _session = session;
                _state = TransportState.Connected;
            }
        }

        if (disposedMeanwhile)
        {
            await CloseQuietlyAsync(session).ConfigureAwait(false);
            throw new ObjectDisposedException(GetType().FullName);
        }

        LogStarted(_logger, context.Self, context.ClusterName);
        RaiseStateChanged(TransportState.Connected);

        // The supervisor raises every later event, so it starts only after this one, keeping them in order.
        lock (_gate)
        {
            if (!_disposed)
            {
                _supervisor = Task.Run(() => SuperviseAsync(_lifetime.Token), CancellationToken.None);
            }
        }

        // A shutdown between declaring the topology and installing the session was ignored, because
        // the session was not current yet.
        if (!session.IsOpen)
        {
            OnSessionLost(session, "the connection closed while starting");
        }
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The transport has not been started.</exception>
    public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        PublishAsync(isBroadcast: false, RabbitMqTopology.RoutingKey(recipient), payload, ct);

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The transport has not been started.</exception>
    public ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        PublishAsync(isBroadcast: true, string.Empty, payload, ct);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Session? session;
        Session? lostSession;
        Task? supervisor;
        bool raiseFaulted;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            session = _session;
            lostSession = _lostSession;
            supervisor = _supervisor;
            _session = null;
            _lostSession = null;
            raiseFaulted = _started && _state != TransportState.Faulted;
            if (raiseFaulted)
            {
                _state = TransportState.Faulted;
            }
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);

        // The supervisor closes any connection it opened once it sees the cancellation. When this call
        // comes from a StateChanged handler the supervisor runs, waiting for it would deadlock.
        if (supervisor is not null && !s_inSupervisor.Value)
        {
            await supervisor.ConfigureAwait(false);
        }

        // Closing the session deletes the exclusive inbox, so the node id is free again once this returns.
        if (session is not null)
        {
            await CloseQuietlyAsync(session).ConfigureAwait(false);
        }

        if (lostSession is not null)
        {
            await CloseQuietlyAsync(lostSession).ConfigureAwait(false);
        }

        if (raiseFaulted)
        {
            RaiseStateChanged(TransportState.Faulted);
        }
    }

    private async ValueTask PublishAsync(bool isBroadcast, string routingKey, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        Session? session;
        string exchange;
        lock (_gate)
        {
            if (!_started && !_starting)
            {
                throw new InvalidOperationException("The transport has not been started.");
            }

            session = _session;
            exchange = isBroadcast ? _controlExchange : _rpcExchange;
        }

        // A send that cannot go out now is dropped, like a message the broker loses, so the engine
        // never waits for the broker and never sees an exception from its transport.
        if (session is null || _state != TransportState.Connected)
        {
            CountDropped("disconnected");
            return;
        }

        if (session.IsBlocked)
        {
            CountDropped("blocked");
            return;
        }

        if (payload.Length > _options.MaxMessageSize)
        {
            CountDropped("oversized");
            LogOversizedDropped(_logger, payload.Length, _options.MaxMessageSize);
            return;
        }

        await _publishLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await session.PublishChannel.BasicPublishAsync(exchange, routingKey, mandatory: false, _publishProperties, payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AlreadyClosedException or OperationInterruptedException or ObjectDisposedException or IOException)
        {
            CountDropped("publish_failed");
            LogPublishFailed(_logger, ex);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private void CountDropped(string reason)
    {
        Interlocked.Increment(ref _droppedMessageCount);
        s_droppedMessages.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    /// <summary>
    /// Opens a connection, declares the topology and starts consuming the inbox. On failure the
    /// connection is closed and the exception is rethrown.
    /// </summary>
    private async Task<Session> ConnectAsync(TransportContext context, CancellationToken ct)
    {
        var cluster = context.ClusterName;
        var inbox = RabbitMqTopology.Inbox(cluster, context.Self);
        var factory = new ConnectionFactory
        {
            Uri = new Uri(_options.ConnectionString),
            ClientProvidedName = $"raftmq {cluster} {context.Self}",

            // The client closes the whole connection on a larger inbound message, so this limit is
            // never tighter than the client default: a peer with a larger MaxMessageSize must not be
            // able to disconnect this node. The broker's max_message_size bounds what arrives.
            MaxInboundMessageBodySize = Math.Max((uint)_options.MaxMessageSize, ConnectionFactory.DefaultMaxInboundMessageBodySize),

            // The transport reconnects by itself, with backoff, and declares the exclusive inbox again.
            // The client's own recovery retries at a fixed interval and gives up on a held inbox.
            AutomaticRecoveryEnabled = false,
            TopologyRecoveryEnabled = false,
        };

        IConnection? connection = null;
        try
        {
            connection = await factory.CreateConnectionAsync(ct).ConfigureAwait(false);
            var consumeChannel = await connection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);

            // Exchanges are not auto-delete: one node's last unbind must not delete an exchange that
            // another node is about to bind to.
            await consumeChannel.ExchangeDeclareAsync(_rpcExchange, ExchangeType.Direct, durable: false, autoDelete: false, cancellationToken: ct).ConfigureAwait(false);
            await consumeChannel.ExchangeDeclareAsync(_controlExchange, ExchangeType.Fanout, durable: false, autoDelete: false, cancellationToken: ct).ConfigureAwait(false);

            var arguments = new Dictionary<string, object?>
            {
                ["x-message-ttl"] = (int)_options.MessageTtl.TotalMilliseconds,
            };
            try
            {
                await consumeChannel.QueueDeclareAsync(inbox, durable: false, exclusive: true, autoDelete: true, arguments, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == ResourceLocked)
            {
                throw new InvalidOperationException(
                    $"Node {context.Self} is already live in cluster '{cluster}': another connection holds its inbox queue '{inbox}'.",
                    ex);
            }

            await consumeChannel.QueueBindAsync(inbox, _rpcExchange, RabbitMqTopology.RoutingKey(context.Self), cancellationToken: ct).ConfigureAwait(false);
            await consumeChannel.QueueBindAsync(inbox, _controlExchange, string.Empty, cancellationToken: ct).ConfigureAwait(false);

            var publishChannel = await connection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);
            var session = new Session(connection, consumeChannel, publishChannel, inbox);

            // Manual acks with a prefetch bound what the client buffers: with auto-ack the broker pushes
            // as fast as it can, and the client queues deliveries without limit while the handler lags.
            await consumeChannel.BasicQosAsync(prefetchSize: 0, prefetchCount: (ushort)_options.PrefetchCount, global: false, ct).ConfigureAwait(false);

            var consumer = new AsyncEventingBasicConsumer(consumeChannel);
            var onMessage = context.OnMessage;
            consumer.ReceivedAsync += (_, args) => DeliverAsync(session, onMessage, args);

            // Any of these ends the session: a lost connection, a closed channel, or the broker
            // cancelling the consumer because the inbox was deleted.
            connection.ConnectionShutdownAsync += (_, args) => OnSessionShutdownAsync(session, args);
            consumeChannel.ChannelShutdownAsync += (_, args) => OnSessionShutdownAsync(session, args);
            publishChannel.ChannelShutdownAsync += (_, args) => OnSessionShutdownAsync(session, args);
            consumer.UnregisteredAsync += (_, _) =>
            {
                OnSessionLost(session, "the broker cancelled the inbox consumer");
                return Task.CompletedTask;
            };
            connection.ConnectionBlockedAsync += (_, args) =>
            {
                session.IsBlocked = true;
                LogBlocked(_logger, args.Reason);
                return Task.CompletedTask;
            };
            connection.ConnectionUnblockedAsync += (_, _) =>
            {
                session.IsBlocked = false;
                LogUnblocked(_logger);
                return Task.CompletedTask;
            };

            await consumeChannel.BasicConsumeAsync(inbox, autoAck: false, consumerTag: string.Empty, noLocal: false, exclusive: true, arguments: null, consumer, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (connection is not null)
            {
                await CloseQuietlyAsync(connection).ConfigureAwait(false);
            }

            throw;
        }
    }

    private Task OnSessionShutdownAsync(Session session, ShutdownEventArgs args)
    {
        OnSessionLost(session, $"{args.ReplyCode} {args.ReplyText}");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Hands a lost session to the supervisor. Only the current session counts, and only once.
    /// </summary>
    private void OnSessionLost(Session session, string reason)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_session, session))
            {
                return;
            }

            _session = null;
            _lostSession = session;
            _lostReason = reason;
            _state = TransportState.Reconnecting;
        }

        _sessionLost.Release();
    }

    /// <summary>
    /// Runs from a successful start until dispose: waits for the session to be lost, then reconnects.
    /// All Reconnecting and Connected events after the start come from here, so they stay in order.
    /// </summary>
    private async Task SuperviseAsync(CancellationToken token)
    {
        s_inSupervisor.Value = true;
        try
        {
            while (true)
            {
                await _sessionLost.WaitAsync(token).ConfigureAwait(false);

                Session? lost;
                string reason;
                lock (_gate)
                {
                    lost = _lostSession;
                    reason = _lostReason;
                    _lostSession = null;
                }

                LogConnectionLost(_logger, reason);
                RaiseStateChanged(TransportState.Reconnecting);

                // A lost channel can leave the connection open, and it still holds the exclusive inbox.
                if (lost is not null)
                {
                    await CloseQuietlyAsync(lost).ConfigureAwait(false);
                }

                await ReconnectAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Disposed.
        }
    }

    private async Task ReconnectAsync(CancellationToken token)
    {
        var context = _context!;
        for (var attempt = 0; ; attempt++)
        {
#pragma warning disable CA5394 // Jitter only spreads reconnects over time; it needs no secure randomness.
            var delay = RabbitMqReconnectBackoff.Delay(attempt, _options.ReconnectInitialDelay, _options.ReconnectMaxDelay, Random.Shared.NextDouble());
#pragma warning restore CA5394
            await Task.Delay(delay, token).ConfigureAwait(false);

            Session session;
            try
            {
                session = await ConnectAsync(context, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // Any failure to connect is retried until the transport is disposed.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogReconnectFailed(_logger, attempt + 1, ex);
                continue;
            }

            bool installed;
            lock (_gate)
            {
                installed = !_disposed;
                if (installed)
                {
                    _session = session;
                    _state = TransportState.Connected;
                }
            }

            if (!installed)
            {
                await CloseQuietlyAsync(session).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return;
            }

            LogReconnected(_logger, attempt + 1);
            RaiseStateChanged(TransportState.Connected);

            // See StartAsync: a shutdown before the session was installed was ignored.
            if (!session.IsOpen)
            {
                OnSessionLost(session, "the connection closed while reconnecting");
            }

            return;
        }
    }

    private async Task DeliverAsync(Session session, Func<InboundMessage, ValueTask> onMessage, BasicDeliverEventArgs args)
    {
        if (args.Body.Length > _options.MaxMessageSize)
        {
            // The client accepts up to its own, larger limit (see ConnectAsync), so the node's limit
            // is applied here, before the body is copied or read.
            CountDropped("oversized_inbound");
            LogOversizedInbound(args.Body.Length);
        }
        else
        {
            // The client reuses the body buffer after this handler returns, and the engine keeps the
            // payload, so it is copied.
            var payload = args.Body.ToArray();
            try
            {
                await onMessage(new InboundMessage(payload)).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A failing callback must not stop the consumer; the message is dropped.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCallbackFailed(_logger, ex);
            }
        }

        // Every delivery is acked, dropped ones too, or the prefetch window would fill and stop delivery.
        // Acks go out in batches (one ack with multiple covers every earlier delivery), which saves a
        // frame per message. A batch is at most a quarter of the prefetch, so the handled deliveries
        // still waiting for their ack never fill the window, even when no more messages arrive.
        session.HandledUnacked++;
        if (session.HandledUnacked < _ackBatch)
        {
            return;
        }

        session.HandledUnacked = 0;
        try
        {
            await session.ConsumeChannel.BasicAckAsync(args.DeliveryTag, multiple: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AlreadyClosedException or OperationInterruptedException or ObjectDisposedException or IOException)
        {
            // The channel is gone, so the session is lost and the supervisor reconnects; the inbox,
            // with any unacked message, goes away with the connection.
            LogAckFailed(_logger, ex);
        }
    }

    private void LogOversizedInbound(int size)
    {
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextOversizedInboundWarning);
        if (now >= next
            && Interlocked.CompareExchange(ref _nextOversizedInboundWarning, now + OversizedInboundWarningIntervalMs, next) == next)
        {
            LogOversizedInboundDropped(_logger, LogLevel.Warning, size, _options.MaxMessageSize);
        }
        else
        {
            LogOversizedInboundDropped(_logger, LogLevel.Debug, size, _options.MaxMessageSize);
        }
    }

    /// <summary>
    /// Deletes the inbox, then closes the connection.
    /// </summary>
    /// <remarks>
    /// The broker deletes an exclusive queue only after the owning connection's process has exited,
    /// which can be later than the client's <c>connection.close-ok</c>. A new connection that declares
    /// the inbox in that window gets <c>RESOURCE_LOCKED</c>. Deleting the queue first makes the node id
    /// free as soon as this method returns: <c>queue.delete-ok</c> comes after the queue is gone.
    /// </remarks>
    private async Task CloseQuietlyAsync(Session session)
    {
        if (session.ConsumeChannel.IsOpen)
        {
            try
            {
                using var timeout = new CancellationTokenSource(s_inboxDeleteTimeout);
                await session.ConsumeChannel.QueueDeleteAsync(session.Inbox, ifUnused: false, ifEmpty: false, cancellationToken: timeout.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Best effort; closing the connection deletes the inbox anyway, only later.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogInboxDeleteFailed(_logger, ex);
            }
        }

        await CloseQuietlyAsync(session.Connection).ConfigureAwait(false);
    }

    private async Task CloseQuietlyAsync(IConnection connection)
    {
        try
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Closing is best effort; the broker drops the connection's objects either way.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCloseFailed(_logger, ex);
        }

        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // See above.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCloseFailed(_logger, ex);
        }
    }

    private void RaiseStateChanged(TransportState state)
    {
        try
        {
            StateChanged?.Invoke(this, state);
        }
#pragma warning disable CA1031 // The contract says handlers must not throw; a faulty one must not break the transport.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogStateHandlerFailed(_logger, ex);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "RabbitMQ transport started for node {NodeId} in cluster '{Cluster}'.")]
    private static partial void LogStarted(ILogger logger, NodeId nodeId, string cluster);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "RabbitMQ connection lost ({Reason}); reconnecting.")]
    private static partial void LogConnectionLost(ILogger logger, string reason);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Dropped an outgoing message of {Size} bytes: larger than MaxMessageSize ({MaxMessageSize} bytes).")]
    private static partial void LogOversizedDropped(ILogger logger, int size, int maxMessageSize);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Dropped an outgoing message: publishing failed.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "The message callback threw; the message was dropped.")]
    private static partial void LogCallbackFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "Closing the RabbitMQ connection failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "A StateChanged handler threw.")]
    private static partial void LogStateHandlerFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "Reconnect attempt {Attempt} to RabbitMQ failed; retrying with backoff.")]
    private static partial void LogReconnectFailed(ILogger logger, int attempt, Exception exception);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "Reconnected to RabbitMQ after {Attempts} attempt(s).")]
    private static partial void LogReconnected(ILogger logger, int attempts);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "The RabbitMQ broker blocked publishing ({Reason}); outgoing messages are dropped until it unblocks.")]
    private static partial void LogBlocked(ILogger logger, string reason);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "The RabbitMQ broker unblocked publishing.")]
    private static partial void LogUnblocked(ILogger logger);

    [LoggerMessage(EventId = 13, Message = "Dropped an incoming message of {Size} bytes: larger than MaxMessageSize ({MaxMessageSize} bytes). A peer sends larger messages than this node accepts; use the same MaxMessageSize, MaxBatchBytes and SnapshotChunkBytes on every node. Further drops within a minute are logged at Debug.")]
    private static partial void LogOversizedInboundDropped(ILogger logger, LogLevel level, int size, int maxMessageSize);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "Acknowledging an incoming message failed: the inbox channel is closed.")]
    private static partial void LogAckFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Deleting the inbox before closing the RabbitMQ connection failed; the broker deletes it when the connection is gone.")]
    private static partial void LogInboxDeleteFailed(ILogger logger, Exception exception);

    /// <summary>
    /// One connection with its two channels, from a successful connect until it is lost or closed.
    /// </summary>
    private sealed class Session(IConnection connection, IChannel consumeChannel, IChannel publishChannel, string inbox)
    {
        private volatile bool _isBlocked;

        public IConnection Connection { get; } = connection;

        public IChannel ConsumeChannel { get; } = consumeChannel;

        public IChannel PublishChannel { get; } = publishChannel;

        public string Inbox { get; } = inbox;

        public bool IsBlocked
        {
            get => _isBlocked;
            set => _isBlocked = value;
        }

        public bool IsOpen => Connection.IsOpen && ConsumeChannel.IsOpen && PublishChannel.IsOpen;

        /// <summary>
        /// Gets or sets how many handled deliveries wait for an ack. Only the consumer's handler uses
        /// it, and the client runs that handler one delivery at a time.
        /// </summary>
        public int HandledUnacked { get; set; }
    }
}
