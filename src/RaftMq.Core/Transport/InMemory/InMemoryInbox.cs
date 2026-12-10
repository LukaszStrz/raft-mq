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
    private readonly Lock _pauseGate = new();
    private Task _pump = Task.CompletedTask;
    private TaskCompletionSource? _resumed;
    private volatile bool _stopped;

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
            _ =>
            {
                hub.CountUndelivered(-1);
                hub.CountDrop();
            });
    }

    public void Start() => _pump = Task.Run(PumpAsync);

    public void Post(ReadOnlyMemory<byte> payload)
    {
        // Counted before the write, so the count never dips below the messages still to hand out.
        _hub.CountUndelivered(1);
        if (!_channel.Writer.TryWrite(payload))
        {
            _hub.CountUndelivered(-1);
        }
    }

    /// <summary>
    /// Holds delivery after the callback in progress, if any, returns. Messages keep queuing in the
    /// bounded inbox, as in a broker queue whose consumer stopped.
    /// </summary>
    public void Pause()
    {
        lock (_pauseGate)
        {
            // A stopped pump is never resumed again, so pausing it would hang StopAsync.
            if (_stopped)
            {
                return;
            }

            _resumed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal bool IsPaused
    {
        get
        {
            lock (_pauseGate)
            {
                return _resumed is not null;
            }
        }
    }

    public void Resume()
    {
        TaskCompletionSource? resumed;
        lock (_pauseGate)
        {
            resumed = _resumed;
            _resumed = null;
        }

        resumed?.TrySetResult();
    }

    /// <summary>
    /// Stops accepting messages, drops the undelivered ones and waits for an in-flight callback,
    /// unless it is called from that callback, which would wait for itself.
    /// </summary>
    public Task StopAsync()
    {
        lock (_pauseGate)
        {
            _stopped = true;
        }

        _channel.Writer.TryComplete();
        while (_channel.Reader.TryRead(out _))
        {
            _hub.CountUndelivered(-1);
        }

        // A paused pump must wake up to see that it is stopped.
        Resume();

        return ReferenceEquals(CurrentPump.Value, this) ? Task.CompletedTask : _pump;
    }

    private async Task PumpAsync()
    {
        CurrentPump.Value = this;
        while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_channel.Reader.TryRead(out var payload))
            {
                await WhilePausedAsync().ConfigureAwait(false);
                if (_stopped)
                {
                    _hub.CountUndelivered(-1);
                    return;
                }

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
                finally
                {
                    _hub.CountUndelivered(-1);
                }
            }
        }
    }

    private Task WhilePausedAsync()
    {
        lock (_pauseGate)
        {
            return _resumed?.Task ?? Task.CompletedTask;
        }
    }
}
