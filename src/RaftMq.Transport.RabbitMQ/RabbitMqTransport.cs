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
/// published without publisher confirms and without <c>mandatory</c>, and consumed with auto-ack:
/// Raft tolerates lost messages and resends what matters. Because the inbox is exclusive, a second
/// process that starts with a node id that is already live fails to declare it, and
/// <see cref="StartAsync"/> throws <see cref="InvalidOperationException"/>.
/// </para>
/// <para>
/// A transport is started once. If the connection is lost, the transport reports
/// <see cref="TransportState.Faulted"/> and drops further sends. <see cref="DisposeAsync"/> closes the
/// connection, which deletes the inbox and frees the node id. Do not dispose the transport from
/// inside <see cref="TransportContext.OnMessage"/>.
/// </para>
/// </remarks>
public sealed partial class RabbitMqTransport : ITransport
{
    // AMQP reply code a broker sends when another connection holds an exclusive queue.
    private const ushort ResourceLocked = 405;

    private readonly RabbitMqTransportOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly BasicProperties _publishProperties = new() { DeliveryMode = DeliveryModes.Transient };
    private string _rpcExchange = string.Empty;
    private string _controlExchange = string.Empty;
    private IConnection? _connection;
    private IChannel? _publishChannel;
    private IChannel? _consumeChannel;
    private bool _starting;
    private bool _started;
    private bool _disposed;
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
        };
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler<TransportState>? StateChanged;

    /// <inheritdoc />
    public int MaxMessageSize => _options.MaxMessageSize;

    /// <inheritdoc />
    public TransportState State => _state;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// The cluster name is empty or too long for a RabbitMQ queue name, or the node id is the all-zero value.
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
        }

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

            // Lost connections are reported as Faulted. Reconnecting with backoff is T32.
            AutomaticRecoveryEnabled = false,
            TopologyRecoveryEnabled = false,
        };

        IConnection? connection = null;
        try
        {
            connection = await factory.CreateConnectionAsync(ct).ConfigureAwait(false);
            var consumeChannel = await connection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);
            var rpcExchange = RabbitMqTopology.RpcExchange(cluster);
            var controlExchange = RabbitMqTopology.ControlExchange(cluster);

            // Exchanges are not auto-delete: one node's last unbind must not delete an exchange that
            // another node is about to bind to.
            await consumeChannel.ExchangeDeclareAsync(rpcExchange, ExchangeType.Direct, durable: false, autoDelete: false, cancellationToken: ct).ConfigureAwait(false);
            await consumeChannel.ExchangeDeclareAsync(controlExchange, ExchangeType.Fanout, durable: false, autoDelete: false, cancellationToken: ct).ConfigureAwait(false);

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

            await consumeChannel.QueueBindAsync(inbox, rpcExchange, RabbitMqTopology.RoutingKey(context.Self), cancellationToken: ct).ConfigureAwait(false);
            await consumeChannel.QueueBindAsync(inbox, controlExchange, string.Empty, cancellationToken: ct).ConfigureAwait(false);

            var publishChannel = await connection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);

            var consumer = new AsyncEventingBasicConsumer(consumeChannel);
            var onMessage = context.OnMessage;
            consumer.ReceivedAsync += (_, args) => DeliverAsync(onMessage, args);

            connection.ConnectionShutdownAsync += OnShutdownAsync;
            consumeChannel.ChannelShutdownAsync += OnShutdownAsync;
            publishChannel.ChannelShutdownAsync += OnShutdownAsync;

            lock (_gate)
            {
                _rpcExchange = rpcExchange;
                _controlExchange = controlExchange;
                _connection = connection;
                _consumeChannel = consumeChannel;
                _publishChannel = publishChannel;
            }

            await consumeChannel.BasicConsumeAsync(inbox, autoAck: true, consumerTag: string.Empty, noLocal: false, exclusive: true, arguments: null, consumer, ct).ConfigureAwait(false);

            bool disposedMeanwhile;
            lock (_gate)
            {
                disposedMeanwhile = _disposed;
                _starting = false;
                _started = true;
                if (!disposedMeanwhile)
                {
                    _state = TransportState.Connected;
                }
            }

            ObjectDisposedException.ThrowIf(disposedMeanwhile, this);
            LogStarted(_logger, context.Self, cluster, inbox);
            RaiseStateChanged(TransportState.Connected);
        }
        catch
        {
            lock (_gate)
            {
                _starting = false;
                _connection = null;
                _consumeChannel = null;
                _publishChannel = null;
            }

            if (connection is not null)
            {
                await CloseQuietlyAsync(connection).ConfigureAwait(false);
            }

            throw;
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
        IConnection? connection;
        bool wasStarted;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            wasStarted = _started;
            connection = _connection;
            _connection = null;
            _consumeChannel = null;
            _publishChannel = null;
            if (wasStarted && _state != TransportState.Faulted)
            {
                _state = TransportState.Faulted;
            }
            else
            {
                wasStarted = false;
            }
        }

        if (wasStarted)
        {
            RaiseStateChanged(TransportState.Faulted);
        }

        // Closing the connection deletes the exclusive inbox, so the node id is free again.
        if (connection is not null)
        {
            await CloseQuietlyAsync(connection).ConfigureAwait(false);
        }
    }

    private async ValueTask PublishAsync(bool isBroadcast, string routingKey, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IChannel? channel;
        string exchange;
        lock (_gate)
        {
            if (!_started && !_starting)
            {
                throw new InvalidOperationException("The transport has not been started.");
            }

            channel = _publishChannel;
            exchange = isBroadcast ? _controlExchange : _rpcExchange;
        }

        // A send after dispose or after the connection is lost is dropped, like a message the broker
        // loses, so the engine never sees an exception from its transport.
        if (channel is null || _state != TransportState.Connected)
        {
            return;
        }

        if (payload.Length > _options.MaxMessageSize)
        {
            LogOversizedDropped(_logger, payload.Length, _options.MaxMessageSize);
            return;
        }

        await _publishLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await channel.BasicPublishAsync(exchange, routingKey, mandatory: false, _publishProperties, payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AlreadyClosedException or OperationInterruptedException or ObjectDisposedException or IOException)
        {
            LogPublishFailed(_logger, ex);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task DeliverAsync(Func<InboundMessage, ValueTask> onMessage, BasicDeliverEventArgs args)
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

    private Task OnShutdownAsync(object? sender, ShutdownEventArgs args)
    {
        bool changed;
        lock (_gate)
        {
            changed = !_disposed && _state == TransportState.Connected;
            if (changed)
            {
                _state = TransportState.Faulted;
            }
        }

        if (changed)
        {
            LogConnectionLost(_logger, args.ReplyCode, args.ReplyText);
            RaiseStateChanged(TransportState.Faulted);
        }

        return Task.CompletedTask;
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

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "RabbitMQ transport started for node {NodeId} in cluster '{Cluster}' (inbox '{Inbox}').")]
    private static partial void LogStarted(ILogger logger, NodeId nodeId, string cluster, string inbox);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "RabbitMQ connection lost ({ReplyCode} {ReplyText}); the transport is faulted.")]
    private static partial void LogConnectionLost(ILogger logger, ushort replyCode, string replyText);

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
}
