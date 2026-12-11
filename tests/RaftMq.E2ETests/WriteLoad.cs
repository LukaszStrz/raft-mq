using System.Collections.Concurrent;

namespace RaftMq.E2ETests;

/// <summary>
/// A client that keeps writing new keys, each through the next running node in turn, and remembers
/// which writes were acknowledged. <see cref="VerifyAsync"/> then checks that none of them was lost.
/// </summary>
internal sealed class WriteLoad : IAsyncDisposable
{
    private readonly TestCluster _cluster;
    private readonly string _prefix;
    private readonly ConcurrentDictionary<string, string> _acknowledged = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _attempts;

    private WriteLoad(TestCluster cluster, string prefix)
    {
        _cluster = cluster;
        _prefix = prefix;
        _loop = Task.Run(RunAsync);
    }

    public int Attempts => Volatile.Read(ref _attempts);

    public int Acknowledged => _acknowledged.Count;

    public static WriteLoad Start(TestCluster cluster, string prefix = "w") => new(cluster, prefix);

    /// <summary>Writes one more key through <paramref name="node"/> and records it if acknowledged.</summary>
    public async Task<bool> WriteAsync(NodeProcess node)
    {
        var i = Interlocked.Increment(ref _attempts);
        var key = $"{_prefix}-{i:D6}";
        var value = $"{node.Name}:{i}";
        if (await node.TryPutAsync(key, value))
        {
            _acknowledged[key] = value;
            return true;
        }

        return false;
    }

    /// <summary>Stops writing and waits for the write in flight.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await _loop;
    }

    /// <summary>
    /// Reads every key from each running node with a read barrier, and checks that every
    /// acknowledged write is there with its value.
    /// </summary>
    public async Task VerifyAsync(TimeSpan timeout)
    {
        Assert.True(Acknowledged > 0, "No write was acknowledged.");
        foreach (var node in _cluster.Running)
        {
            var (items, _) = await _cluster.WaitForAsync($"a consistent read from {node.Name}", timeout, node.TryGetItemsAsync);
            var lost = _acknowledged
                .Where(w => !items.TryGetValue(w.Key, out var value) || value != w.Value)
                .Select(static w => w.Key)
                .Order(StringComparer.Ordinal)
                .ToList();
            lost.Should().BeEmpty($"every acknowledged write must be on {node.Name} ({Acknowledged} acknowledged of {Attempts} attempted)");
        }

        _cluster.Log($"No acknowledged write lost: {Acknowledged} acknowledged of {Attempts} attempted.");
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await StopAsync();
        }

        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        var turn = 0;
        while (!_stop.IsCancellationRequested)
        {
            var nodes = _cluster.Running;
            if (nodes.Count == 0)
            {
                await Task.Delay(50);
                continue;
            }

            await WriteAsync(nodes[turn++ % nodes.Count]);

            // About 20 writes a second: steady load without flooding a 3-node cluster on one machine.
            try
            {
                await Task.Delay(50, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
