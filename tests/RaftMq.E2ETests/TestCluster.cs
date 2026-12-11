using System.Diagnostics;

namespace RaftMq.E2ETests;

/// <summary>
/// The sample node processes of one cluster, with waits that poll their status. Disposing it kills
/// every node that is still running.
/// </summary>
internal sealed class TestCluster : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private readonly string _rabbitMq;
    private readonly ITestOutputHelper? _log;
    // Replaced, never changed, on each start: the write load reads it from another thread.
    private volatile NodeProcess[] _nodes = [];
    private int _started;

    public TestCluster(RabbitMqBroker broker, string prefix, ITestOutputHelper? log)
    {
        _rabbitMq = broker.ConnectionString;
        _log = log;

        // A fresh name per cluster: the tests share one broker, and one test can form many clusters.
        Name = $"{prefix}-{Guid.NewGuid():N}"[..20];
    }

    public string Name { get; }

    /// <summary>The nodes that have been started and not killed or stopped.</summary>
    public IReadOnlyList<NodeProcess> Running => [.. _nodes.Where(static n => !n.HasExited)];

    /// <summary>Starts <paramref name="count"/> node processes at once and waits for their endpoints.</summary>
    public async Task<NodeProcess[]> StartAsync(int count)
    {
        var started = new NodeProcess[count];
        for (var i = 0; i < count; i++)
        {
            started[i] = NodeProcess.Start($"{Name[..1]}{++_started}", Name, _rabbitMq);
            _nodes = [.. _nodes, started[i]];
        }

        await Task.WhenAll(started.Select(static n => n.WaitUntilRunningAsync(TimeSpan.FromSeconds(30))));
        return started;
    }

    /// <summary>The leader's status, once every running node agrees on it.</summary>
    public async Task<NodeStatus?> TryGetAgreedLeaderAsync(IReadOnlyCollection<NodeProcess>? nodes = null)
    {
        nodes ??= Running;
        var statuses = await Task.WhenAll(nodes.Select(static n => n.TryGetStatusAsync()));
        if (statuses.Any(static s => s is null))
        {
            return null;
        }

        var leader = statuses.SingleOrDefault(static s => s!.IsLeader);
        return leader is not null && statuses.All(s => s!.LeaderId == leader.Id && s.Term == leader.Term)
            ? leader
            : null;
    }

    /// <summary>The status of whichever running node is leader now, or <see langword="null"/>.</summary>
    public async Task<NodeStatus?> TryGetLeaderAsync()
    {
        var statuses = await Task.WhenAll(Running.Select(static n => n.TryGetStatusAsync()));
        return statuses.Where(static s => s is { IsLeader: true }).MaxBy(static s => s!.Term);
    }

    public NodeProcess Node(string id) => _nodes.Single(n => n.Id == id);

    /// <summary>
    /// Polls <paramref name="condition"/> until it returns a value, and returns it with the time it
    /// took. Fails the test with every node's output after <paramref name="timeout"/>.
    /// </summary>
    public async Task<(T Value, TimeSpan Elapsed)> WaitForAsync<T>(string what, TimeSpan timeout, Func<Task<T?>> condition)
        where T : class
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (await condition() is { } value)
            {
                return (value, stopwatch.Elapsed);
            }

            if (stopwatch.Elapsed > timeout)
            {
                Assert.Fail($"Timed out after {timeout} waiting for: {what}.{Environment.NewLine}{DescribeNodes()}");
            }

            await Task.Delay(PollInterval);
        }
    }

    /// <summary>Waits for the running nodes to agree on a leader whose voters are exactly them.</summary>
    public Task<(NodeStatus Value, TimeSpan Elapsed)> WaitForFormedAsync(TimeSpan timeout) =>
        WaitForAsync($"cluster {Name} to elect a leader of all {Running.Count} running nodes", timeout, async () =>
        {
            var leader = await TryGetAgreedLeaderAsync();
            var ids = Running.Select(static n => n.Id).Order(StringComparer.Ordinal);
            return leader is not null && leader.Voters.Order(StringComparer.Ordinal).SequenceEqual(ids) ? leader : null;
        });

    public void Log(string message) => _log?.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] {message}");

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
    }

    private string DescribeNodes() => string.Join(
        Environment.NewLine,
        _nodes.Select(static n => $"--- {n.Name} ({n.Id}, exited: {n.HasExited}) ---{Environment.NewLine}{Tail(n.Output, 40)}"));

    private static string Tail(string text, int lines) =>
        string.Join(Environment.NewLine, text.Split(Environment.NewLine).TakeLast(lines));
}
