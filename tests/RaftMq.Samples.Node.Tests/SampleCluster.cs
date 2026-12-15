using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net.Http.Json;
using RaftMq.Hosting;
using RaftMq.Transport.InMemory;

namespace RaftMq.Samples.Node.Tests;

/// <summary>
/// Sample nodes in this process, each a full <see cref="NodeApp"/> with its control endpoint on a free
/// port, over one <see cref="InMemoryTransportHub"/> instead of RabbitMQ, with fast timing.
/// </summary>
internal sealed class SampleCluster : IAsyncDisposable
{
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private readonly List<SampleNode> _nodes = [];

    public InMemoryTransportHub Hub { get; } = new();

    public string ClusterName { get; } = "sample-" + Guid.NewGuid().ToString("N")[..8];

    public IReadOnlyList<SampleNode> Nodes => _nodes;

    /// <summary>Starts <paramref name="count"/> nodes, each with <paramref name="extraArgs"/> after the usual ones.</summary>
    public async Task<IReadOnlyList<SampleNode>> StartAsync(int count, string bootstrap, params string[] extraArgs)
    {
        var nodes = Enumerable.Range(0, count)
            .Select(_ => new SampleNode(NodeApp.Build(
                ["--cluster", ClusterName, "--bootstrap", bootstrap, "--leave-on-shutdown", "false", "--Logging:LogLevel:Default", "None", .. extraArgs],
                _ => new InMemoryTransport(Hub),
                FastTiming)))
            .ToList();
        _nodes.AddRange(nodes);
        await Task.WhenAll(nodes.Select(static node => node.App.StartAsync(TestContext.Current.CancellationToken)));
        return nodes;
    }

    /// <summary>Waits until one running node leads every running node, and returns its status.</summary>
    public static async Task<StatusResponse> WaitForLeaderAsync(IReadOnlyCollection<SampleNode> members)
    {
        StatusResponse? leader = null;
        await EventuallyAsync(async () =>
        {
            var statuses = await Task.WhenAll(members.Select(static node => node.StatusAsync()));
            // Right after an election, a deposed leader can still report Leader until it hears the
            // new term, so two leaders can show at once: wait until only one is left.
            var leaders = statuses.Where(static status => status is { Role: "Leader" }).ToList();
            leader = leaders.Count == 1 ? leaders[0] : null;
            return leader is not null
                && statuses.All(status => status is not null && status.LeaderId == leader.Id && status.Voters.Length == members.Count);
        });
        return leader!;
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(WaitTimeout);
        while (!await condition())
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
    }

    /// <summary>
    /// Faster than the defaults, but with election timeouts long enough that a busy CI runner
    /// (test assemblies run in parallel) doesn't start elections the tests don't expect: these
    /// tests write over HTTP, which has no proposal id to retry with after a leader change.
    /// </summary>
    private static void FastTiming(RaftMqOptions options)
    {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.ElectionTimeoutMin = TimeSpan.FromMilliseconds(1000);
        options.ElectionTimeoutMax = TimeSpan.FromMilliseconds(2000);
        options.DiscoveryHeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.StaleNodeTimeout = TimeSpan.FromSeconds(5);
        options.LeaveTimeout = TimeSpan.FromSeconds(5);
        options.BootstrapTimeout = TimeSpan.FromSeconds(10);
    }
}

internal sealed class SampleNode(WebApplication app) : IAsyncDisposable
{
    private bool _disposed;

    public WebApplication App { get; } = app;

    public HttpClient Http { get; } = new()
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<ControlEndpoint>().Url),
        Timeout = SampleCluster.WaitTimeout,
    };

    /// <summary>Returns the node's status, or <see langword="null"/> while it has none to give.</summary>
    public async Task<StatusResponse?> StatusAsync()
    {
        if (_disposed)
        {
            return null;
        }

        using var response = await Http.GetAsync(new Uri("/status", UriKind.Relative), TestContext.Current.CancellationToken);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync(ControlJsonContext.Default.StatusResponse, TestContext.Current.CancellationToken)
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Http.Dispose();
        try
        {
            await App.StopAsync(CancellationToken.None);
        }
        finally
        {
            await App.DisposeAsync();
        }
    }
}
