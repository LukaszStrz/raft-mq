using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace RaftMq.Samples.Node.Tests;

public sealed class ParentProcessWatcherTests
{
    [Fact]
    public async Task A_running_parent_keeps_the_node_running()
    {
        var lifetime = new FakeLifetime();
        using var watcher = new ParentProcessWatcher(Environment.ProcessId, lifetime, NullLogger<ParentProcessWatcher>.Instance);

        await watcher.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await watcher.StopAsync(TestContext.Current.CancellationToken);

        lifetime.StopRequested.Should().BeFalse();
    }

    [Fact]
    public async Task The_node_stops_when_the_parent_exits()
    {
        using var parent = StartShortLivedProcess();
        var lifetime = new FakeLifetime();
        using var watcher = new ParentProcessWatcher(parent.Id, lifetime, NullLogger<ParentProcessWatcher>.Instance);

        await watcher.StartAsync(TestContext.Current.CancellationToken);
        await parent.WaitForExitAsync(TestContext.Current.CancellationToken);

        await lifetime.Stopped.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await watcher.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_parent_that_is_already_gone_stops_the_node_at_once()
    {
        using var parent = StartShortLivedProcess();
        await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
        var lifetime = new FakeLifetime();
        using var watcher = new ParentProcessWatcher(parent.Id, lifetime, NullLogger<ParentProcessWatcher>.Instance);

        await watcher.StartAsync(TestContext.Current.CancellationToken);

        await lifetime.Stopped.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await watcher.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Starts a process that exits after about a second, on Linux and Windows.</summary>
    private static Process StartShortLivedProcess()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 2 127.0.0.1 > nul")
            : new ProcessStartInfo("sleep", "1");
        info.UseShellExecute = false;
        return Process.Start(info)!;
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public bool StopRequested => _stopped.Task.IsCompleted;

        public Task Stopped => _stopped.Task;

        public void StopApplication() => _stopped.TrySetResult();
    }
}
