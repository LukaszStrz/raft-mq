using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace RaftMq.Transport.Conformance;

/// <summary>
/// The contract tests every <see cref="ITransport"/> plugin must pass (see the remarks on
/// <see cref="ITransport"/>). A plugin's test project derives a class from this one and implements
/// <see cref="CreateTransportAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The contract allows a transport to lose or duplicate messages, but these tests check the transport
/// itself, so they run over a fault-free path: a message sent to a live node is expected to arrive,
/// exactly once. Run them without injected faults.
/// </para>
/// <para>
/// Every test uses its own random cluster names, so the tests can share one broker and run in
/// parallel. Transports created through <see cref="CreateTransportAsync"/> are disposed after each test.
/// </para>
/// </remarks>
public abstract class TransportConformanceTests : IAsyncLifetime
{
    private readonly ConcurrentBag<ITransport> _transports = [];

    /// <summary>
    /// Gets how long a test waits for a message that must arrive.
    /// </summary>
    protected virtual TimeSpan DeliveryTimeout => TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long a test waits to be confident that a message will not arrive. Tests first wait
    /// for a message that must arrive after it, so this only covers reordering.
    /// </summary>
    protected virtual TimeSpan QuietPeriod => TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Gets how long a send to a node that stopped reading may take before it counts as blocking.
    /// </summary>
    protected virtual TimeSpan NonBlockingSendLimit => TimeSpan.FromSeconds(5);

    /// <summary>
    /// Creates a new, not yet started transport connected to the shared broker. Every call must
    /// return a separate instance, as if it were in a separate process.
    /// </summary>
    /// <returns>The transport.</returns>
    protected abstract ValueTask<ITransport> CreateTransportAsync();

    /// <summary>
    /// Makes the broker drop the connection of a started node, as a broker restart or a network
    /// failure would, without the transport's help. The default does nothing and returns
    /// <see langword="false"/>, which skips the reconnect test: override it in plugins whose broker
    /// can be disconnected from outside.
    /// </summary>
    /// <param name="cluster">The node's cluster name.</param>
    /// <param name="node">The node whose connection to drop.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns><see langword="true"/> if the connection was dropped.</returns>
    protected virtual ValueTask<bool> ForceDisconnectAsync(string cluster, NodeId node, CancellationToken ct) =>
        ValueTask.FromResult(false);

    /// <inheritdoc />
    public virtual ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <inheritdoc />
    public virtual async ValueTask DisposeAsync()
    {
        var failures = new List<Exception>();
        foreach (var transport in _transports)
        {
            try
            {
                await transport.DisposeAsync();
            }
#pragma warning disable CA1031 // Every transport must be disposed; the failures are rethrown together below.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failures.Add(ex);
            }
        }

        GC.SuppressFinalize(this);
        if (failures.Count > 0)
        {
            throw new AggregateException("Disposing the test's transports failed.", failures);
        }
    }

    [Fact]
    public async Task New_transport_is_not_started_and_has_a_message_size_limit()
    {
        var transport = await CreateTrackedTransportAsync();

        transport.State.Should().Be(TransportState.NotStarted);
        transport.MaxMessageSize.Should().BePositive();
    }

    [Fact]
    public async Task Start_connects_and_raises_StateChanged()
    {
        var transport = await CreateTrackedTransportAsync();
        var states = new ConcurrentQueue<TransportState>();
        transport.StateChanged += (_, state) => states.Enqueue(state);

        await transport.StartAsync(new TransportContext(NewClusterName(), NodeId.New(), _ => ValueTask.CompletedTask), TestContext.Current.CancellationToken);

        transport.State.Should().Be(TransportState.Connected);
        await WaitUntilAsync(() => states.Contains(TransportState.Connected));
    }

    [Fact]
    public async Task Send_delivers_the_payload_unchanged_to_the_recipient_only()
    {
        var cluster = NewClusterName();
        var sender = await StartNodeAsync(cluster);
        var recipient = await StartNodeAsync(cluster);
        var bystander = await StartNodeAsync(cluster);
        byte[] payload = [0, 1, 2, 254, 255];

        await sender.Transport.SendAsync(recipient.Id, payload, Ct);
        await sender.Transport.SendAsync(bystander.Id, Text("marker"), Ct);

        await recipient.WaitForAsync(p => p.SequenceEqual(payload), DeliveryTimeout);
        await bystander.WaitForAsync(p => p.SequenceEqual(Text("marker")), DeliveryTimeout);
        await Task.Delay(QuietPeriod, Ct);
        recipient.Received.Should().ContainSingle();
        bystander.Received.Should().ContainSingle();
        sender.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Send_to_self_is_delivered()
    {
        var node = await StartNodeAsync(NewClusterName());

        await node.Transport.SendAsync(node.Id, Text("loopback"), Ct);

        await node.WaitForAsync(p => p.SequenceEqual(Text("loopback")), DeliveryTimeout);
    }

    [Fact]
    public async Task Payload_buffer_can_be_reused_after_send_returns()
    {
        var cluster = NewClusterName();
        var sender = await StartNodeAsync(cluster);
        var recipient = await StartNodeAsync(cluster);
        var buffer = Text("first");

        await sender.Transport.SendAsync(recipient.Id, buffer, Ct);
        Array.Fill(buffer, (byte)'x');
        await sender.Transport.BroadcastAsync(Text("done"), Ct);

        await recipient.WaitForAsync(p => p.SequenceEqual(Text("done")), DeliveryTimeout);
        recipient.Received.Should().ContainSingle(p => p.SequenceEqual(Text("first")));
    }

    [Fact]
    public async Task Broadcast_reaches_every_node_of_the_cluster_including_the_sender()
    {
        var cluster = NewClusterName();
        var nodes = new List<Node>();
        for (var i = 0; i < 4; i++)
        {
            nodes.Add(await StartNodeAsync(cluster));
        }

        await nodes[0].Transport.BroadcastAsync(Text("hello"), Ct);

        foreach (var node in nodes)
        {
            await node.WaitForAsync(p => p.SequenceEqual(Text("hello")), DeliveryTimeout);
        }
    }

    [Fact]
    public async Task Clusters_on_the_same_broker_never_see_each_other()
    {
        var nodeId = NodeId.New();
        var blue = await StartNodeAsync(NewClusterName(), nodeId);
        var blueOther = await StartNodeAsync(blue.Cluster);
        var green = await StartNodeAsync(NewClusterName(), nodeId);

        // Same node id in both clusters: a point-to-point send must stay in the sender's cluster.
        await blueOther.Transport.SendAsync(nodeId, Text("blue-direct"), Ct);
        await blueOther.Transport.BroadcastAsync(Text("blue-broadcast"), Ct);
        await green.Transport.BroadcastAsync(Text("green-broadcast"), Ct);

        await blue.WaitForAsync(p => p.SequenceEqual(Text("blue-direct")), DeliveryTimeout);
        await blue.WaitForAsync(p => p.SequenceEqual(Text("blue-broadcast")), DeliveryTimeout);
        await blueOther.WaitForAsync(p => p.SequenceEqual(Text("blue-broadcast")), DeliveryTimeout);
        await green.WaitForAsync(p => p.SequenceEqual(Text("green-broadcast")), DeliveryTimeout);
        await Task.Delay(QuietPeriod, Ct);

        blue.Received.Should().NotContain(p => p.SequenceEqual(Text("green-broadcast")));
        blueOther.Received.Should().NotContain(p => p.SequenceEqual(Text("green-broadcast")));
        green.Received.Should().ContainSingle().Which.Should().Equal(Text("green-broadcast"));
    }

    [Fact]
    public async Task Send_to_an_unknown_node_does_not_throw()
    {
        var node = await StartNodeAsync(NewClusterName());

        var send = async () => await node.Transport.SendAsync(NodeId.New(), Text("nobody"), Ct);

        await send.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Sends_do_not_block_when_the_recipient_stops_reading()
    {
        var cluster = NewClusterName();
        var sender = await StartNodeAsync(cluster);
        using var release = new SemaphoreSlim(0);
        var recipientId = NodeId.New();
        var recipientTransport = await CreateTrackedTransportAsync();
        await recipientTransport.StartAsync(
            new TransportContext(cluster, recipientId, async _ => await release.WaitAsync()),
            Ct);

        try
        {
            var payload = new byte[1024];
            var stopwatch = Stopwatch.StartNew();
            for (var i = 0; i < 10_000; i++)
            {
                await sender.Transport.SendAsync(recipientId, payload, Ct);
                if (i % 10 == 0)
                {
                    await sender.Transport.BroadcastAsync(payload, Ct);
                }
            }

            stopwatch.Elapsed.Should().BeLessThan(NonBlockingSendLimit);
        }
        finally
        {
            release.Release(int.MaxValue / 2);
        }
    }

    [Fact]
    public async Task Concurrent_sends_are_safe()
    {
        var cluster = NewClusterName();
        var recipient = await StartNodeAsync(cluster);
        var senders = new List<Node>();
        for (var i = 0; i < 4; i++)
        {
            senders.Add(await StartNodeAsync(cluster));
        }

        await Task.WhenAll(senders.Select((sender, s) => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                await sender.Transport.SendAsync(recipient.Id, Text($"{s}:{i}"), Ct);
            }
        })));

        // Over a fault-free path (see the class remarks) every message arrives once and intact.
        var sent = senders.SelectMany((_, s) => Enumerable.Range(0, 25).Select(i => $"{s}:{i}"));
        await WaitUntilAsync(() => recipient.Received.Count >= 100);
        await Task.Delay(QuietPeriod, Ct);
        recipient.Received.Select(p => Encoding.UTF8.GetString(p)).Should().BeEquivalentTo(sent);
    }

    [Fact]
    public async Task Second_start_with_a_live_node_id_fails()
    {
        var cluster = NewClusterName();
        var first = await StartNodeAsync(cluster);
        var second = await CreateTrackedTransportAsync();

        var start = () => second.StartAsync(new TransportContext(cluster, first.Id, _ => ValueTask.CompletedTask), Ct);

        await start.Should().ThrowAsync<InvalidOperationException>();

        // The live node keeps receiving its traffic.
        var sender = await StartNodeAsync(cluster);
        await sender.Transport.SendAsync(first.Id, Text("still-mine"), Ct);
        await first.WaitForAsync(p => p.SequenceEqual(Text("still-mine")), DeliveryTimeout);
    }

    [Fact]
    public async Task Node_id_can_be_reused_after_the_transport_is_disposed()
    {
        var cluster = NewClusterName();
        var first = await StartNodeAsync(cluster);
        await first.Transport.DisposeAsync();

        var restarted = await StartNodeAsync(cluster, first.Id);
        var sender = await StartNodeAsync(cluster);
        await sender.Transport.SendAsync(first.Id, Text("welcome-back"), Ct);

        await restarted.WaitForAsync(p => p.SequenceEqual(Text("welcome-back")), DeliveryTimeout);
    }

    [Fact]
    public async Task Transport_reconnects_after_the_broker_drops_its_connection()
    {
        var cluster = NewClusterName();
        var node = await StartNodeAsync(cluster);
        var peer = await StartNodeAsync(cluster);
        var states = new ConcurrentQueue<TransportState>();
        node.Transport.StateChanged += (_, state) => states.Enqueue(state);

        if (!await ForceDisconnectAsync(cluster, node.Id, Ct))
        {
            Assert.Skip("This transport cannot be disconnected from outside.");
        }

        // The engine sees the outage only as State changes: Reconnecting, then Connected again.
        await WaitUntilAsync(() => states.Contains(TransportState.Reconnecting));
        await WaitUntilAsync(() => states.SkipWhile(s => s != TransportState.Reconnecting).Contains(TransportState.Connected));
        node.Transport.State.Should().Be(TransportState.Connected);

        // Once Connected again, the topology is back: the node receives direct and broadcast
        // messages and can send both.
        await peer.Transport.SendAsync(node.Id, Text("direct-after"), Ct);
        await peer.Transport.BroadcastAsync(Text("broadcast-after"), Ct);
        await node.Transport.SendAsync(peer.Id, Text("reply-after"), Ct);
        await node.Transport.BroadcastAsync(Text("node-broadcast-after"), Ct);

        await node.WaitForAsync(p => p.SequenceEqual(Text("direct-after")), DeliveryTimeout);
        await node.WaitForAsync(p => p.SequenceEqual(Text("broadcast-after")), DeliveryTimeout);
        await node.WaitForAsync(p => p.SequenceEqual(Text("node-broadcast-after")), DeliveryTimeout);
        await peer.WaitForAsync(p => p.SequenceEqual(Text("reply-after")), DeliveryTimeout);
        await peer.WaitForAsync(p => p.SequenceEqual(Text("node-broadcast-after")), DeliveryTimeout);
    }

    /// <summary>
    /// Gets the cancellation token of the running test.
    /// </summary>
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a transport that is disposed after the test.
    /// </summary>
    /// <returns>The transport, not started.</returns>
    protected async Task<ITransport> CreateTrackedTransportAsync()
    {
        var transport = await CreateTransportAsync();
        _transports.Add(transport);
        return transport;
    }

    private static string NewClusterName() => "conformance-" + Guid.NewGuid().ToString("N");

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    private async Task<Node> StartNodeAsync(string cluster, NodeId? id = null)
    {
        var transport = await CreateTrackedTransportAsync();
        var node = new Node(cluster, id ?? NodeId.New(), transport);
        await transport.StartAsync(new TransportContext(cluster, node.Id, node.OnMessageAsync), Ct);
        return node;
    }

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.Should().BeLessThan(DeliveryTimeout, "the expected messages should have arrived by now");
            await Task.Delay(10, Ct);
        }
    }

    private sealed class Node(string cluster, NodeId id, ITransport transport)
    {
        public string Cluster { get; } = cluster;

        public NodeId Id { get; } = id;

        public ITransport Transport { get; } = transport;

        public ConcurrentQueue<byte[]> Received { get; } = new();

        public ValueTask OnMessageAsync(InboundMessage message)
        {
            Received.Enqueue(message.Payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public async Task WaitForAsync(Func<byte[], bool> match, TimeSpan timeout)
        {
            var deadline = Stopwatch.StartNew();
            while (!Received.Any(match))
            {
                deadline.Elapsed.Should().BeLessThan(timeout, $"node {Id} should have received the expected message");
                await Task.Delay(10, Ct);
            }
        }
    }
}
