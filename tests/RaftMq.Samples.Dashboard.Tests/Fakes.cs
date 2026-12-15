using System.Collections.Concurrent;
using RaftMq.Samples.Dashboard.Monitoring;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Tests;

/// <summary>Records each launch and hands out <see cref="FakeProcess"/>es that exit when a test says so.</summary>
internal sealed class FakeLauncher : INodeProcessLauncher
{
    private int _nextId = 1000;

    public List<FakeProcess> Processes { get; } = [];

    /// <summary>When set, the next launch throws it, as a missing node assembly would.</summary>
    public Exception? Failure { get; set; }

    public INodeProcess Launch(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, Action<string> onOutput)
    {
        if (Failure is { } failure)
        {
            throw failure;
        }

        var process = new FakeProcess(++_nextId, arguments, onOutput) { Environment = environment };
        Processes.Add(process);
        return process;
    }
}

internal sealed class FakeProcess(int id, IReadOnlyList<string> arguments, Action<string> onOutput) : INodeProcess
{
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Id { get; } = id;

    public IReadOnlyList<string> Arguments { get; } = arguments;

    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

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

    /// <summary>The status each control URL answers; a URL that has none fails as unreachable.</summary>
    public ConcurrentDictionary<Uri, NodeStatusReport> Statuses { get; } = new();

    public ConcurrentDictionary<Uri, Dictionary<string, string>> Items { get; } = new();

    /// <summary>Control URLs whose status call throws this instead, as a malformed answer would.</summary>
    public ConcurrentDictionary<Uri, Exception> StatusFailures { get; } = new();

    public Task<NodeStatusReport> GetStatusAsync(Uri controlUrl, CancellationToken ct) =>
        StatusFailures.TryGetValue(controlUrl, out var failure) ? Task.FromException<NodeStatusReport>(failure)
        : Statuses.TryGetValue(controlUrl, out var status) ? Task.FromResult(status)
        : Task.FromException<NodeStatusReport>(new HttpRequestException("Connection refused"));

    public Task<IReadOnlyDictionary<string, string>> GetItemsAsync(Uri controlUrl, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(Items.GetValueOrDefault(controlUrl) ?? []);

    public Task<NodeLogReport> GetLogAsync(Uri controlUrl, long? from, int limit, CancellationToken ct) =>
        Task.FromException<NodeLogReport>(new HttpRequestException("Connection refused"));

    public async Task<string?> WriteAsync(Uri controlUrl, string key, string? value, CancellationToken ct)
    {
        await RecordAsync(controlUrl, value is null ? $"delete {key}" : $"set {key}={value}");
        return null;
    }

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
