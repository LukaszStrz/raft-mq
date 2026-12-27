using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RaftMq.Hosting;
using RaftMq.Transport.InMemory;

namespace RaftMq.IntegrationTests;

/// <summary>
/// Hosted nodes of one cluster over one <see cref="InMemoryTransportHub"/>, each in its own
/// <see cref="IHost"/> built through <c>AddRaftMq</c>, with timing fast enough for tests on the
/// real clock.
/// </summary>
internal sealed class HostedCluster : IAsyncDisposable
{
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private readonly List<HostedNode> _nodes = [];

    public InMemoryTransportHub Hub { get; } = new();

    public string ClusterName { get; } = "it-" + Guid.NewGuid().ToString("N")[..8];

    public IReadOnlyList<HostedNode> Nodes => _nodes;

    /// <summary>
    /// Fast timing for tests: elections within a few hundred milliseconds, stale members after 2 s.
    /// </summary>
    public static void FastTiming(RaftMqOptions options)
    {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(30);
        options.ElectionTimeoutMin = TimeSpan.FromMilliseconds(200);
        options.ElectionTimeoutMax = TimeSpan.FromMilliseconds(400);
        options.DiscoveryHeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.StaleNodeTimeout = TimeSpan.FromSeconds(2);
        options.LeaveTimeout = TimeSpan.FromSeconds(5);
        options.BootstrapTimeout = TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Builds a host for one node, without starting it.
    /// </summary>
    public HostedNode Create(Action<RaftMqOptions>? configure = null, Action<IRaftMqBuilder>? build = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = WaitTimeout);
        var raft = builder.Services
            .AddRaftMq(options =>
            {
                options.ClusterName = ClusterName;
                FastTiming(options);
                configure?.Invoke(options);
            })
            .UseInMemoryTransport(Hub)
            .UseStateMachine<KeyValueStateMachine>();
        build?.Invoke(raft);
        var node = new HostedNode(builder.Build());
        _nodes.Add(node);
        return node;
    }

    /// <summary>
    /// Builds and starts a host for one node.
    /// </summary>
    public async Task<HostedNode> StartAsync(Action<RaftMqOptions>? configure = null, Action<IRaftMqBuilder>? build = null)
    {
        var node = Create(configure, build);
        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        return node;
    }

    /// <summary>
    /// Starts <paramref name="count"/> nodes at once with <see cref="BootstrapMode.ExpectInitialMembers"/>
    /// and waits until one of them leads all of them as voters.
    /// </summary>
    public async Task<IReadOnlyList<HostedNode>> StartClusterAsync(int count, Action<RaftMqOptions>? configure = null, Action<IRaftMqBuilder>? build = null)
    {
        var nodes = Enumerable.Range(0, count)
            .Select(_ => Create(
                options =>
                {
                    options.Bootstrap = BootstrapMode.ExpectInitialMembers(count);
                    configure?.Invoke(options);
                },
                build))
            .ToList();
        await Task.WhenAll(nodes.Select(node => node.Host.StartAsync(TestContext.Current.CancellationToken)));
        await WaitUntilAsync(() => Leader(nodes) is { } leader && leader.Node.Configuration.Voters.Count == count, "the bootstrap set to elect a leader");
        return nodes;
    }

    /// <summary>
    /// Gets the node among <paramref name="nodes"/> that leads, if exactly one does and the others
    /// follow it.
    /// </summary>
    public static HostedNode? Leader(IEnumerable<HostedNode> nodes)
    {
        var running = nodes.Where(node => !node.Stopped).ToList();
        var leaders = running.Where(node => node.Node.IsLeader).ToList();
        return leaders.Count == 1 && running.All(node => node.Node.LeaderId == leaders[0].Node.Id) ? leaders[0] : null;
    }

    public HostedNode? Leader() => Leader(_nodes);

    /// <summary>
    /// Waits until every running node follows one leader, and returns it.
    /// </summary>
    public async Task<HostedNode> WaitForLeaderAsync()
    {
        HostedNode? leader = null;
        await WaitUntilAsync(() => (leader = Leader()) is not null, "every running node to follow one leader");
        return leader!;
    }

    /// <summary>
    /// Removes <paramref name="node"/> through the leader, trying again while the leader still commits
    /// the first entry of its term or another membership change (a configuration takes effect when
    /// appended, before it commits), and when leadership moves.
    /// </summary>
    public async Task RemoveMemberAsync(NodeId node)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (true)
        {
            try
            {
                await (await WaitForLeaderAsync()).Node.RemoveMemberAsync(node, TestContext.Current.CancellationToken);
                return;
            }
            catch (Exception ex) when (ex is MembershipChangeInProgressException or NotLeaderException && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? WaitTimeout);
        while (!Safe(condition))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Proposes <paramref name="command"/> through <paramref name="node"/> the way an application
    /// should when elections can happen: until <see cref="WaitTimeout"/>, a
    /// <see cref="NotLeaderException"/> is retried (with the same id once one was issued), and a
    /// <see cref="ProposalOutcomeUnknownException"/> with the same id, so the command applies at most once.
    /// </summary>
    public static async Task<ReadOnlyMemory<byte>> ProposeAsync(HostedNode node, byte[] command)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        ProposalId? id = null;
        while (true)
        {
            try
            {
                return id is { } retry
                    ? await node.Node.ProposeAsync(command, retry, TestContext.Current.CancellationToken)
                    : await node.Node.ProposeAsync(command, TestContext.Current.CancellationToken);
            }
            catch (NotLeaderException) when (DateTime.UtcNow < deadline)
            {
                // No leader known, or the leader just changed: nothing new was proposed.
            }
            catch (ProposalOutcomeUnknownException e) when (e.ProposalId is { } unknown && DateTime.UtcNow < deadline)
            {
                id = unknown;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    public static byte[] Set(string key, string value) => KeyValueStateMachine.SetCommand(key, Encoding.UTF8.GetBytes(value));

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
    }

    private static bool Safe(Func<bool> condition)
    {
        try
        {
            return condition();
        }
        catch (InvalidOperationException)
        {
            // Includes ObjectDisposedException: a node being replaced.
            return false;
        }
    }
}

/// <summary>
/// One host running one Raft node.
/// </summary>
internal sealed class HostedNode(IHost host) : IAsyncDisposable
{
    public IHost Host { get; } = host;

    public IRaftNode Node => Host.Services.GetRequiredService<IRaftNode>();

    public KeyValueStateMachine State => Host.Services.GetRequiredService<IStateMachineAccessor<KeyValueStateMachine>>().Current;

    public bool Stopped { get; private set; }

    public async Task StopAsync()
    {
        Stopped = true;
        await Host.StopAsync(TestContext.Current.CancellationToken);
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        Stopped = true;
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Host is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
        else
        {
            Host.Dispose();
        }
    }
}
