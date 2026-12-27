using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Storage;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Runs <see cref="RaftNode"/>s over one InMemory hub on a <see cref="FakeTimeProvider"/>, and
/// plays scripted peers whose messages the test writes by hand.
/// </summary>
internal sealed class NodeTestKit : IAsyncDisposable
{
    public const string Cluster = "test";

    private readonly List<IAsyncDisposable> _owned = [];

    /// <summary>
    /// Creates a kit whose hub delays messages, if at all, by the kit's clock.
    /// </summary>
    public NodeTestKit() => Hub = new InMemoryTransportHub(Time, new Random(1));

    public FakeTimeProvider Time { get; } = new(T0);

    public InMemoryTransportHub Hub { get; }

    public List<RaftNode> Nodes { get; } = [];

    public IEnumerable<RaftNode> Leaders => Nodes.Where(n => n.IsLeader);

    /// <summary>
    /// Gets more conditions <see cref="SettleAsync"/> waits for, such as storage writes in progress,
    /// which a node's loop does not count as busy.
    /// </summary>
    public List<Func<bool>> IdleChecks { get; } = [];

    /// <summary>
    /// Starts a node with a static <paramref name="configuration"/>, or, if it is
    /// <see langword="null"/>, one that bootstraps with <c>ExpectInitialMembers(3)</c> unless
    /// <paramref name="configure"/> sets another mode.
    /// </summary>
    public async Task<RaftNode> StartAsync(
        NodeId id,
        ClusterConfiguration? configuration,
        IRaftStorage? storage = null,
        int seed = 1,
        IStateMachine? stateMachine = null,
        Action<RaftNodeBuilder>? configure = null)
    {
        var builder = new RaftNodeBuilder(Cluster)
            .WithNodeId(id)
            .WithRandom(new Random(seed))
            .UseStateMachine(stateMachine ?? new KeyValueStateMachine())
            .UseTransport(new InMemoryTransport(Hub))
            .UseStorage(storage ?? new GatedStorage())
            .UseTimeProvider(Time);
        if (configuration is not null)
        {
            builder.WithStaticConfiguration(configuration);
        }

        configure?.Invoke(builder);
        var node = (RaftNode)await builder.StartAsync(TestContext.Current.CancellationToken);
        Nodes.Add(node);
        _owned.Add(node);
        return node;
    }

    /// <summary>
    /// Stops a node as a crash would, from the cluster's view: it disposes the node, which closes its
    /// transport and storage, and leaves the kit's list of nodes.
    /// </summary>
    public async Task StopAsync(RaftNode node)
    {
        Nodes.Remove(node);
        _owned.Remove(node);
        await node.DisposeAsync();
    }

    public async Task<ScriptedPeer> StartPeerAsync(NodeId id)
    {
        var peer = new ScriptedPeer(id, new InMemoryTransport(Hub));
        await peer.StartAsync();
        _owned.Add(peer);
        return peer;
    }

    /// <summary>
    /// Waits until every node's loop is idle, twice in a row, so that what the last step sent has
    /// been handled.
    /// </summary>
    public async Task SettleAsync()
    {
        var idleRounds = 0;
        for (var i = 0; i < 500 && idleRounds < 2; i++)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
            idleRounds = Nodes.All(n => n.IsIdle) && IdleChecks.All(check => check()) ? idleRounds + 1 : 0;
        }
    }

    /// <summary>
    /// Moves the clock forward in small steps, settling after each, for <paramref name="duration"/>.
    /// </summary>
    public async Task RunForAsync(TimeSpan duration, TimeSpan? step = null)
    {
        var size = step ?? TimeSpan.FromMilliseconds(50);
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += size)
        {
            Time.Advance(size);
            await SettleAsync();
        }
    }

    /// <summary>
    /// Moves the clock forward until <paramref name="condition"/> holds, or fails after <paramref name="limit"/>.
    /// </summary>
    public async Task RunUntilAsync(Func<bool> condition, TimeSpan limit, string because)
    {
        var step = TimeSpan.FromMilliseconds(50);
        await SettleAsync();
        for (var elapsed = TimeSpan.Zero; !condition(); elapsed += step)
        {
            elapsed.Should().BeLessThan(limit, because);
            Time.Advance(step);
            await SettleAsync();
        }
    }

    /// <summary>
    /// Waits in real time, without moving the clock, until <paramref name="condition"/> holds.
    /// </summary>
    public static async Task EventuallyAsync(Func<bool> condition, string because)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        condition().Should().BeTrue(because);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }
}

/// <summary>
/// A node the test plays by hand: it sends the messages the test writes and records what it receives.
/// Discovery broadcasts are kept apart from the Raft messages, in <see cref="Discovery"/>.
/// </summary>
internal sealed class ScriptedPeer(NodeId id, ITransport transport) : IAsyncDisposable
{
    private readonly ConcurrentQueue<Envelope> _received = new();
    private readonly ConcurrentQueue<Envelope> _discovery = new();

    public NodeId Id => id;

    public IReadOnlyCollection<Envelope> Received => _received;

    public IReadOnlyCollection<Envelope> Discovery => _discovery;

    public IEnumerable<T> ReceivedBodies<T>()
        where T : MessageBody => _received.Select(e => e.Body).OfType<T>();

    public Task StartAsync() => transport.StartAsync(
        new TransportContext(NodeTestKit.Cluster, id, message =>
        {
            var envelope = JsonMessageSerializer.Default.Deserialize(message.Payload);
            (envelope.Body is Announce or RaftMq.Messages.Heartbeat ? _discovery : _received).Enqueue(envelope);
            return default;
        }),
        TestContext.Current.CancellationToken);

    public ValueTask SendAsync(NodeId to, long term, MessageBody body, string incarnation)
    {
        var envelope = new Envelope(ProtocolVersion.Current, NodeTestKit.Cluster, id, to, term, incarnation, body);
        return transport.SendAsync(to, JsonMessageSerializer.Default.Serialize(envelope), TestContext.Current.CancellationToken);
    }

    public ValueTask BroadcastAsync(long term, MessageBody body, string incarnation)
    {
        var envelope = new Envelope(ProtocolVersion.Current, NodeTestKit.Cluster, id, null, term, incarnation, body);
        return transport.BroadcastAsync(JsonMessageSerializer.Default.Serialize(envelope), TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => transport.DisposeAsync();
}
