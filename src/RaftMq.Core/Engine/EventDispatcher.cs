using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace RaftMq.Engine;

/// <summary>
/// Raises a node's events on the thread pool, one at a time and in the order they were queued,
/// so that a handler that blocks or waits on the node never stalls the node's loops.
/// </summary>
internal sealed partial class EventDispatcher
{
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ILogger _logger;

    public EventDispatcher(ILogger logger)
    {
        _logger = logger;
        _ = Task.Run(RunAsync, CancellationToken.None);
    }

    /// <summary>
    /// Queues an event. Events queued after <see cref="Stop"/> are dropped.
    /// </summary>
    public void Raise(Action raise) => _events.Writer.TryWrite(raise);

    /// <summary>
    /// Stops raising events. Events already queued are still raised; the call does not wait for
    /// them, so a handler that waits on the stopping node cannot block its disposal.
    /// </summary>
    public void Stop() => _events.Writer.TryComplete();

    private async Task RunAsync()
    {
        await foreach (var raise in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                raise();
            }
            catch (Exception ex)
            {
                // A handler's failure is the application's; it must not stop later events.
                LogHandlerFailed(_logger, ex);
            }
        }
    }

    [LoggerMessage(EventId = 2201, Level = LogLevel.Error, Message = "An event handler of the node threw.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception);
}
