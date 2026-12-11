using RaftMq.Transport;

namespace RaftMq.Samples.Node;

/// <summary>
/// Wraps a transport and drops every message, in and out, while its <see cref="NetworkSwitch"/> is
/// paused. The inner transport stays connected, so resuming needs no reconnect; messages that arrive
/// while paused are lost, as they would be in a partition.
/// </summary>
internal sealed class PausableTransport(ITransport inner, NetworkSwitch networkSwitch) : ITransport
{
    public int MaxMessageSize => inner.MaxMessageSize;

    public TransportState State => inner.State;

    public event EventHandler<TransportState>? StateChanged
    {
        add => inner.StateChanged += value;
        remove => inner.StateChanged -= value;
    }

    public Task StartAsync(TransportContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var onMessage = context.OnMessage;
        return inner.StartAsync(
            context with { OnMessage = message => networkSwitch.Drop() ? ValueTask.CompletedTask : onMessage(message) },
            ct);
    }

    public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        networkSwitch.Drop() ? ValueTask.CompletedTask : inner.SendAsync(recipient, payload, ct);

    public ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        networkSwitch.Drop() ? ValueTask.CompletedTask : inner.BroadcastAsync(payload, ct);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
