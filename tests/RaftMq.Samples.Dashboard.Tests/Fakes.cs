using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Tests;

/// <summary>Records each launch and hands out <see cref="FakeProcess"/>es that exit when a test says so.</summary>
internal sealed class FakeLauncher : INodeProcessLauncher
{
    private int _nextId = 1000;

    public List<FakeProcess> Processes { get; } = [];

    /// <summary>When set, the next launch throws it, as a missing node assembly would.</summary>
    public Exception? Failure { get; set; }

    public INodeProcess Launch(IReadOnlyList<string> arguments, Action<string> onOutput)
    {
        if (Failure is { } failure)
        {
            throw failure;
        }

        var process = new FakeProcess(++_nextId, arguments, onOutput);
        Processes.Add(process);
        return process;
    }
}

internal sealed class FakeProcess(int id, IReadOnlyList<string> arguments, Action<string> onOutput) : INodeProcess
{
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Id { get; } = id;

    public IReadOnlyList<string> Arguments { get; } = arguments;

    public Task<int> Exited => _exited.Task;

    public int KillCount { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>Whether a kill also ends the process; false simulates one that takes long to die.</summary>
    public bool ExitsOnKill { get; set; } = true;

    public string Argument(string name) => Arguments[Arguments.ToList().IndexOf(name) + 1];

    public void Write(string line) => onOutput(line);

    public void Exit(int code) => _exited.TrySetResult(code);

    public void Kill()
    {
        KillCount++;
        if (ExitsOnKill)
        {
            Exit(137);
        }
    }

    public void Dispose() => Disposed = true;
}

/// <summary>Records control calls; a test can make the next one fail or wait.</summary>
internal sealed class FakeControlClient : INodeControlClient
{
    public List<(Uri Url, string Action)> Calls { get; } = [];

    public Exception? Failure { get; set; }

    /// <summary>When set, each call waits for it, so a test can look at the in-between state.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public Task LeaveAsync(Uri controlUrl, CancellationToken ct) => RecordAsync(controlUrl, "leave");

    public Task SetNetworkPausedAsync(Uri controlUrl, bool paused, CancellationToken ct) =>
        RecordAsync(controlUrl, paused ? "pause" : "resume");

    private async Task RecordAsync(Uri controlUrl, string action)
    {
        Calls.Add((controlUrl, action));
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        if (Failure is { } failure)
        {
            throw failure;
        }
    }
}
