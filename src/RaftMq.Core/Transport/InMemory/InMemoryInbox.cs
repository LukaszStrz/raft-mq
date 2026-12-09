using System.Threading.Channels;

namespace RaftMq.Transport.InMemory;

/// <summary>
/// One node's bounded inbox and the loop that hands its messages to
/// <see cref="TransportContext.OnMessage"/>, one at a time and in arrival order.
/// </summary>
internal sealed class InMemoryInbox
{
    // Set on the delivery loop, so it flows into every callback and whatever the callback awaits.
    private static readonly AsyncLocal<InMemoryInbox?> CurrentPump = new();

    private readonly InMemoryTransportHub _hub;
    private readonly Channel<ReadOnlyMemory<byte>> _channel;
    private readonly Func<InboundMessage, ValueTask> _onMessage;
    private Task _pump = Task.CompletedTask;

    public InMemoryInbox(InMemoryTransportHub hub, Func<InboundMessage, ValueTask> onMessage)
    {
        _hub = hub;
        _onMessage = onMessage;
        _channel = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(hub.InboxCapacity)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false,
            },
            _ => hub.CountDrop());
    }

    public void Start() => _pump = Task.Run(PumpAsync);

    public void Post(ReadOnlyMemory<byte> payload) => _channel.Writer.TryWrite(payload);

    /// <summary>
    /// Stops accepting messages, drops the undelivered ones and waits for an in-flight callback,
    /// unless it is called from that callback, which would wait for itself.
    /// </summary>
    public Task StopAsync()
    {
        _channel.Writer.TryComplete();
        while (_channel.Reader.TryRead(out _))
        {
        }

        return ReferenceEquals(CurrentPump.Value, this) ? Task.CompletedTask : _pump;
    }

    private async Task PumpAsync()
    {
        CurrentPump.Value = this;
        while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_channel.Reader.TryRead(out var payload))
            {
                try
                {
                    await _onMessage(new InboundMessage(payload)).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A throwing callback must not stop delivery; the hub counts it instead.
                catch (Exception)
#pragma warning restore CA1031
                {
                    _hub.CountFailedCallback();
                }
            }
        }
    }
}
