using System.Diagnostics;

namespace RaftMq.Samples.Node;

/// <summary>
/// Stops the node when its parent process exits (<c>--parent-pid</c>). The dashboard kills its nodes
/// when it stops, but it cannot do that when it crashes or is killed itself; this watcher makes sure no
/// node process is left behind then.
/// </summary>
internal sealed partial class ParentProcessWatcher(
    int parentProcessId,
    IHostApplicationLifetime lifetime,
    ILogger<ParentProcessWatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Process parent;
        try
        {
            parent = Process.GetProcessById(parentProcessId);
        }
        catch (ArgumentException)
        {
            // The parent is already gone.
            Stop();
            return;
        }

        using (parent)
        {
            try
            {
                await parent.WaitForExitAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }

        Stop();
    }

    private void Stop()
    {
        LogParentExited(logger, parentProcessId);
        lifetime.StopApplication();
    }

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Parent process {ParentProcessId} has exited; stopping the node")]
    private static partial void LogParentExited(ILogger logger, int parentProcessId);
}
