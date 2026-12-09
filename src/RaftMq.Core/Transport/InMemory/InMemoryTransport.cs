namespace RaftMq.Transport.InMemory;

/// <summary>
/// An <see cref="ITransport"/> that delivers messages inside the process, through an
/// <see cref="InMemoryTransportHub"/>. Use it for tests and single-process demos.
/// </summary>
/// <remarks>
/// <para>
/// Each node's messages are handed to <see cref="TransportContext.OnMessage"/> one at a time, in the
/// order they reached its inbox. Messages for a node that is not started are dropped, as a broker
/// drops messages for a queue that does not exist.
/// </para>
/// <para>
/// A transport is started once. <see cref="DisposeAsync"/> stops it, drops its undelivered messages,
/// waits for a callback in progress to return (unless it is called from that callback) and frees the
/// node id for a new transport. A started transport then reports <see cref="TransportState.Faulted"/>,
/// since it will not carry messages again.
/// </para>
/// </remarks>
public sealed class InMemoryTransport : ITransport
{
    private readonly InMemoryTransportHub _hub;
    private readonly Lock _gate = new();
    private InboxKey _key;
    private InMemoryInbox? _inbox;
    private bool _started;
    private bool _disposed;
    private volatile TransportState _state;

    /// <summary>
    /// Creates a transport on <see cref="InMemoryTransportHub.Shared"/>.
    /// </summary>
    public InMemoryTransport()
        : this(InMemoryTransportHub.Shared)
    {
    }

    /// <summary>
    /// Creates a transport on the given hub.
    /// </summary>
    /// <param name="hub">The hub the transport sends and receives through.</param>
    public InMemoryTransport(InMemoryTransportHub hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        _hub = hub;
    }

    /// <inheritdoc />
    public event EventHandler<TransportState>? StateChanged;

    /// <inheritdoc />
    public int MaxMessageSize => _hub.MaxMessageSize;

    /// <inheritdoc />
    public TransportState State => _state;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The cluster name is empty or the node id is the all-zero value.</exception>
    /// <exception cref="ObjectDisposedException">The transport was disposed.</exception>
    public Task StartAsync(TransportContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(context.ClusterName, nameof(context));
        ArgumentNullException.ThrowIfNull(context.OnMessage, nameof(context));
        if (context.Self == default)
        {
            throw new ArgumentException("The node id must not be the all-zero value.", nameof(context));
        }

        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                throw new InvalidOperationException("The transport is already started.");
            }

            var key = new InboxKey(context.ClusterName, context.Self);
            var inbox = new InMemoryInbox(_hub, context.OnMessage);
            _hub.Register(key, inbox);
            inbox.Start();
            _key = key;
            _inbox = inbox;
            _started = true;
            _state = TransportState.Connected;
        }

        RaiseStateChanged(TransportState.Connected);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The transport has not been started.</exception>
    public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (CanSend())
        {
            _hub.Send(_key.Node, _key with { Node = recipient }, payload);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The transport has not been started.</exception>
    public ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (CanSend())
        {
            _hub.Broadcast(_key, payload);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        InMemoryInbox? inbox;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            inbox = _inbox;
            _inbox = null;
            if (inbox is not null)
            {
                _state = TransportState.Faulted;
            }
        }

        if (inbox is not null)
        {
            _hub.Unregister(_key, inbox);
            RaiseStateChanged(TransportState.Faulted);
            await inbox.StopAsync().ConfigureAwait(false);
        }
    }

    // A send after dispose is dropped, like a send on a closed broker connection, so a node that is
    // shutting down never sees an exception from its transport.
    private bool CanSend()
    {
        lock (_gate)
        {
            if (!_started)
            {
                throw new InvalidOperationException("The transport has not been started.");
            }

            return !_disposed;
        }
    }

    private void RaiseStateChanged(TransportState state)
    {
        try
        {
            StateChanged?.Invoke(this, state);
        }
#pragma warning disable CA1031 // The contract says handlers must not throw; a faulty one must not fail the start.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
