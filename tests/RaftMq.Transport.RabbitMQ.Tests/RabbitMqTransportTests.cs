using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace RaftMq.Transport.RabbitMQ.Tests;

public sealed class RabbitMqTransportTests : IAsyncLifetime
{
    private readonly List<RabbitMqTransport> _transports = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var transport in _transports)
        {
            await transport.DisposeAsync();
        }
    }

    // Tests that need no broker.

    [Fact]
    public void Constructor_validates_the_options()
    {
        var create = () => new RabbitMqTransport(new RabbitMqTransportOptions { MaxMessageSize = 0 });

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Options_are_copied()
    {
        var options = new RabbitMqTransportOptions { MaxMessageSize = 1000 };
        var transport = new RabbitMqTransport(options);

        options.MaxMessageSize = 2000;

        transport.MaxMessageSize.Should().Be(1000);
        transport.State.Should().Be(TransportState.NotStarted);
    }

    [Fact]
    public async Task Start_rejects_a_bad_context_before_connecting()
    {
        var transport = Track(new RabbitMqTransport(new RabbitMqTransportOptions { ConnectionString = "amqp://unreachable.invalid" }));

        var emptyCluster = () => transport.StartAsync(new TransportContext("", NodeId.New(), NoOp), Ct);
        var zeroNode = () => transport.StartAsync(new TransportContext("c", default, NoOp), Ct);
        var longCluster = () => transport.StartAsync(new TransportContext(new string('c', 300), NodeId.New(), NoOp), Ct);

        await emptyCluster.Should().ThrowAsync<ArgumentException>();
        await zeroNode.Should().ThrowAsync<ArgumentException>();
        await longCluster.Should().ThrowAsync<ArgumentException>();
        transport.State.Should().Be(TransportState.NotStarted);
    }

    [Fact]
    public async Task Send_before_start_throws()
    {
        var transport = Track(new RabbitMqTransport(RabbitMqTestBroker.Options()));

        var send = async () => await transport.SendAsync(NodeId.New(), new byte[1], Ct);
        var broadcast = async () => await transport.BroadcastAsync(new byte[1], Ct);

        await send.Should().ThrowAsync<InvalidOperationException>();
        await broadcast.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Dispose_without_start_is_quiet()
    {
        var transport = new RabbitMqTransport(RabbitMqTestBroker.Options());
        var states = new ConcurrentQueue<TransportState>();
        transport.StateChanged += (_, s) => states.Enqueue(s);

        await transport.DisposeAsync();
        await transport.DisposeAsync();

        states.Should().BeEmpty();
        var start = () => transport.StartAsync(new TransportContext("c", NodeId.New(), NoOp), Ct);
        await start.Should().ThrowAsync<ObjectDisposedException>();
    }

    // Tests against the broker.

    [Fact]
    public async Task Oversized_payload_is_dropped_without_an_exception()
    {
        var cluster = NewClusterName();
        var received = new ConcurrentQueue<byte[]>();
        var transport = Track(new RabbitMqTransport(new RabbitMqTransportOptions { ConnectionString = RabbitMqTestBroker.ConnectionString, MaxMessageSize = 16 }));
        var self = NodeId.New();
        await transport.StartAsync(new TransportContext(cluster, self, m => Collect(received, m)), Ct);

        await transport.SendAsync(self, new byte[17], Ct);
        await transport.BroadcastAsync(new byte[17], Ct);
        await transport.SendAsync(self, Encoding.UTF8.GetBytes("fits"), Ct);

        await WaitUntilAsync(() => !received.IsEmpty);
        await Task.Delay(300, Ct);
        received.Should().ContainSingle().Which.Should().Equal(Encoding.UTF8.GetBytes("fits"));
        transport.State.Should().Be(TransportState.Connected);
        transport.DroppedMessageCount.Should().Be(2);
    }

    [Fact]
    public async Task Dispose_reports_Faulted_and_later_sends_are_dropped()
    {
        var transport = new RabbitMqTransport(RabbitMqTestBroker.Options());
        var states = new ConcurrentQueue<TransportState>();
        transport.StateChanged += (_, s) => states.Enqueue(s);
        await transport.StartAsync(new TransportContext(NewClusterName(), NodeId.New(), NoOp), Ct);

        await transport.DisposeAsync();

        transport.State.Should().Be(TransportState.Faulted);
        states.Should().Equal(TransportState.Connected, TransportState.Faulted);
        var send = async () => await transport.SendAsync(NodeId.New(), new byte[1], Ct);
        await send.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Dispose_deletes_the_inbox_before_it_returns()
    {
        // The broker deletes an exclusive queue only some time after its connection closes, so a
        // restart right after dispose could find the inbox still locked (RESOURCE_LOCKED).
        var cluster = NewClusterName();
        var self = NodeId.New();
        var inbox = RabbitMqTopology.Inbox(cluster, self);
        var transport = new RabbitMqTransport(RabbitMqTestBroker.Options());
        await transport.StartAsync(new TransportContext(cluster, self, NoOp), Ct);
        (await RabbitMqManagementApi.QueueExistsAsync(inbox, Ct)).Should().BeTrue();

        await transport.DisposeAsync();

        (await RabbitMqManagementApi.QueueExistsAsync(inbox, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task Callback_exception_does_not_stop_delivery()
    {
        var received = new ConcurrentQueue<byte[]>();
        var transport = Track(new RabbitMqTransport(RabbitMqTestBroker.Options()));
        var self = NodeId.New();
        await transport.StartAsync(
            new TransportContext(NewClusterName(), self, m =>
                m.Payload.Span[0] == 0 ? throw new InvalidOperationException("boom") : Collect(received, m)),
            Ct);

        await transport.SendAsync(self, new byte[] { 0 }, Ct);
        await transport.SendAsync(self, new byte[] { 1 }, Ct);

        await WaitUntilAsync(() => !received.IsEmpty);
        received.Should().ContainSingle().Which.Should().Equal(1);
    }

    [Fact]
    public async Task Incoming_message_larger_than_MaxMessageSize_is_dropped_counted_and_acked()
    {
        // The sender allows larger messages than the receiver, as a misconfigured peer would. The
        // receiver's prefetch of 1 shows that dropped messages are acked: otherwise the first one
        // would hold the window and the small message would never arrive.
        var cluster = NewClusterName();
        var received = new ConcurrentQueue<byte[]>();
        var logger = new FakeLogger<RabbitMqTransport>();
        var receiver = Track(new RabbitMqTransport(
            new RabbitMqTransportOptions { ConnectionString = RabbitMqTestBroker.ConnectionString, MaxMessageSize = 1024, PrefetchCount = 1 },
            logger));
        var sender = Track(new RabbitMqTransport(new RabbitMqTransportOptions { ConnectionString = RabbitMqTestBroker.ConnectionString, MaxMessageSize = 1024 * 1024 }));
        var receiverId = NodeId.New();
        await receiver.StartAsync(new TransportContext(cluster, receiverId, m => Collect(received, m)), Ct);
        await sender.StartAsync(new TransportContext(cluster, NodeId.New(), NoOp), Ct);

        await sender.SendAsync(receiverId, new byte[1025], Ct);
        await sender.SendAsync(receiverId, new byte[64 * 1024], Ct);
        await sender.SendAsync(receiverId, new byte[1024], Ct);
        await sender.SendAsync(receiverId, Encoding.UTF8.GetBytes("fits"), Ct);

        await WaitUntilAsync(() => received.Count == 2);
        received.Select(m => m.Length).Should().Equal(1024, 4);
        receiver.DroppedMessageCount.Should().Be(2);
        sender.DroppedMessageCount.Should().Be(0);
        receiver.State.Should().Be(TransportState.Connected);

        // One warning per minute; the rest go to Debug.
        var drops = logger.Collector.GetSnapshot().Where(r => r.Id.Id == 13).ToList();
        drops.Select(r => r.Level).Should().Equal(LogLevel.Warning, LogLevel.Debug);
        drops[0].Message.Should().Contain("1025 bytes").And.Contain("MaxMessageSize (1024 bytes)");
    }

    [Fact]
    public async Task Deliveries_whose_callback_throws_are_acked()
    {
        var received = new ConcurrentQueue<byte[]>();
        var transport = Track(new RabbitMqTransport(new RabbitMqTransportOptions { ConnectionString = RabbitMqTestBroker.ConnectionString, PrefetchCount = 1 }));
        var self = NodeId.New();
        await transport.StartAsync(
            new TransportContext(NewClusterName(), self, m =>
                m.Payload.Span[0] == 0 ? throw new InvalidOperationException("boom") : Collect(received, m)),
            Ct);

        for (var i = 0; i < 5; i++)
        {
            await transport.SendAsync(self, new byte[] { 0 }, Ct);
        }

        await transport.SendAsync(self, new byte[] { 1 }, Ct);

        await WaitUntilAsync(() => !received.IsEmpty);
        received.Should().ContainSingle().Which.Should().Equal(1);
    }

    [Fact]
    public async Task Batched_acks_never_stall_delivery()
    {
        // With a prefetch of 16 the transport acks every 4th delivery, so up to 3 handled messages
        // wait for their ack. Odd counts and pauses between bursts must not leave the window stuck.
        var received = 0;
        var transport = Track(new RabbitMqTransport(new RabbitMqTransportOptions { ConnectionString = RabbitMqTestBroker.ConnectionString, PrefetchCount = 16 }));
        var self = NodeId.New();
        await transport.StartAsync(
            new TransportContext(NewClusterName(), self, _ =>
            {
                Interlocked.Increment(ref received);
                return ValueTask.CompletedTask;
            }),
            Ct);

        var sent = 0;
        foreach (var burst in new[] { 1, 3, 15, 17, 1001, 1 })
        {
            for (var i = 0; i < burst; i++)
            {
                await transport.SendAsync(self, new byte[] { 1 }, Ct);
            }

            sent += burst;
            await WaitUntilAsync(() => Volatile.Read(ref received) == sent);
        }
    }

    [Fact]
    public async Task A_slow_handler_leaves_waiting_messages_in_the_broker()
    {
        const int Prefetch = 4;
        const int Count = 100;
        var cluster = NewClusterName();
        var self = NodeId.New();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;
        var transport = Track(new RabbitMqTransport(new RabbitMqTransportOptions
        {
            ConnectionString = RabbitMqTestBroker.ConnectionString,
            PrefetchCount = Prefetch,
            MessageTtl = TimeSpan.FromMinutes(1),
        }));
        await transport.StartAsync(
            new TransportContext(cluster, self, async _ =>
            {
                await release.Task;
                Interlocked.Increment(ref received);
            }),
            Ct);

        for (var i = 0; i < Count; i++)
        {
            await transport.SendAsync(self, new byte[] { (byte)i }, Ct);
        }

        try
        {
            // The broker's statistics lag by a few seconds.
            var inbox = RabbitMqTopology.Inbox(cluster, self);
            var stopwatch = Stopwatch.StartNew();
            (long Ready, long Unacked) counts;
            while ((counts = await RabbitMqManagementApi.QueueMessageCountsAsync(inbox, Ct)) != (Count - Prefetch, Prefetch))
            {
                stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), $"the inbox should hold {Count - Prefetch} ready and {Prefetch} unacked messages, but holds {counts}");
                await Task.Delay(200, Ct);
            }
        }
        finally
        {
            // A handler that never returns would keep the transport from closing.
            release.TrySetResult();
        }

        await WaitUntilAsync(() => Volatile.Read(ref received) == Count);
    }

    // Reconnecting, with the management API breaking the connection from outside.

    [Fact]
    public async Task Sends_while_reconnecting_are_dropped_and_counted()
    {
        var cluster = NewClusterName();
        var transport = Track(new RabbitMqTransport(SlowReconnect()));
        var self = NodeId.New();
        await transport.StartAsync(new TransportContext(cluster, self, NoOp), Ct);

        await ForceCloseAsync(cluster, self);
        await WaitUntilAsync(() => transport.State == TransportState.Reconnecting);

        var stopwatch = Stopwatch.StartNew();
        await transport.SendAsync(NodeId.New(), new byte[1], Ct);
        await transport.BroadcastAsync(new byte[1], Ct);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "a send never waits for the broker");
        transport.DroppedMessageCount.Should().Be(2);
    }

    [Fact]
    public async Task Dispose_while_reconnecting_stops_and_frees_the_node_id()
    {
        var cluster = NewClusterName();
        var states = new ConcurrentQueue<TransportState>();
        var transport = new RabbitMqTransport(SlowReconnect());
        transport.StateChanged += (_, s) => states.Enqueue(s);
        var self = NodeId.New();
        await transport.StartAsync(new TransportContext(cluster, self, NoOp), Ct);
        await ForceCloseAsync(cluster, self);
        await WaitUntilAsync(() => states.Contains(TransportState.Reconnecting));

        await transport.DisposeAsync();
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);

        states.Should().Equal(TransportState.Connected, TransportState.Reconnecting, TransportState.Faulted);
        transport.State.Should().Be(TransportState.Faulted);
        var restarted = Track(new RabbitMqTransport(RabbitMqTestBroker.Options()));
        await restarted.StartAsync(new TransportContext(cluster, self, NoOp), Ct);
    }

    [Fact]
    public async Task Reconnect_waits_while_another_process_holds_the_node_id()
    {
        var cluster = NewClusterName();
        var self = NodeId.New();
        var originalReceived = new ConcurrentQueue<byte[]>();
        var original = Track(new RabbitMqTransport(new RabbitMqTransportOptions
        {
            ConnectionString = RabbitMqTestBroker.ConnectionString,
            ReconnectInitialDelay = TimeSpan.FromSeconds(1),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(1500),
        }));
        await original.StartAsync(new TransportContext(cluster, self, m => Collect(originalReceived, m)), Ct);
        var sender = Track(new RabbitMqTransport(RabbitMqTestBroker.Options()));
        await sender.StartAsync(new TransportContext(cluster, NodeId.New(), NoOp), Ct);

        // While the original transport waits to reconnect, another process takes the node id.
        await ForceCloseAsync(cluster, self);
        var impostorReceived = new ConcurrentQueue<byte[]>();
        var impostor = new RabbitMqTransport(RabbitMqTestBroker.Options());
        await StartWithRetryAsync(impostor, new TransportContext(cluster, self, m => Collect(impostorReceived, m)));

        // The original keeps failing to declare the inbox and never takes the impostor's traffic.
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        original.State.Should().Be(TransportState.Reconnecting);
        await sender.SendAsync(self, Encoding.UTF8.GetBytes("to-impostor"), Ct);
        await WaitUntilAsync(() => !impostorReceived.IsEmpty);
        originalReceived.Should().BeEmpty();

        // Once the node id is free, the original reconnects and gets the node's traffic again.
        await impostor.DisposeAsync();
        await WaitUntilAsync(() => original.State == TransportState.Connected);
        await sender.SendAsync(self, Encoding.UTF8.GetBytes("to-original"), Ct);
        await WaitUntilAsync(() => !originalReceived.IsEmpty);
        originalReceived.Should().ContainSingle().Which.Should().Equal(Encoding.UTF8.GetBytes("to-original"));
    }

    [Fact]
    public async Task Dispose_from_a_StateChanged_handler_does_not_deadlock()
    {
        var cluster = NewClusterName();
        var transport = new RabbitMqTransport(FastReconnect());
        using var disposed = new SemaphoreSlim(0);
        transport.StateChanged += (_, s) =>
        {
            if (s == TransportState.Reconnecting)
            {
                // A blocking dispose on the thread that raises the event.
#pragma warning disable VSTHRD002 // The test is about exactly this blocking call.
                transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                disposed.Release();
            }
        };
        var self = NodeId.New();
        await transport.StartAsync(new TransportContext(cluster, self, NoOp), Ct);

        await ForceCloseAsync(cluster, self);

        (await disposed.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().BeTrue();
        transport.State.Should().Be(TransportState.Faulted);
    }

    private static RabbitMqTransportOptions FastReconnect() => new()
    {
        ConnectionString = RabbitMqTestBroker.ConnectionString,
        ReconnectInitialDelay = TimeSpan.FromMilliseconds(50),
        ReconnectMaxDelay = TimeSpan.FromMilliseconds(200),
    };

    // The first attempt comes 1 to 2 seconds after the loss, long enough to act while reconnecting.
    private static RabbitMqTransportOptions SlowReconnect() => new()
    {
        ConnectionString = RabbitMqTestBroker.ConnectionString,
        ReconnectInitialDelay = TimeSpan.FromSeconds(2),
        ReconnectMaxDelay = TimeSpan.FromSeconds(2),
    };

    private static async Task ForceCloseAsync(string cluster, NodeId node) =>
        (await RabbitMqManagementApi.CloseConnectionsAsync(cluster, node, Ct)).Should().BeTrue("the broker should list the node's connection");

    private async Task StartWithRetryAsync(RabbitMqTransport transport, TransportContext context)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await transport.StartAsync(context, Ct);
                _transports.Add(transport);
                return;
            }
            catch (InvalidOperationException) when (stopwatch.Elapsed < TimeSpan.FromSeconds(1))
            {
                // The broker has not deleted the old connection's inbox yet.
                await Task.Delay(20, Ct);
            }
        }
    }

    private static string NewClusterName() => "rabbitmq-tests-" + Guid.NewGuid().ToString("N");

    private static ValueTask NoOp(InboundMessage message) => ValueTask.CompletedTask;

    private static ValueTask Collect(ConcurrentQueue<byte[]> received, InboundMessage message)
    {
        received.Enqueue(message.Payload.ToArray());
        return ValueTask.CompletedTask;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
            await Task.Delay(10, Ct);
        }
    }

    private RabbitMqTransport Track(RabbitMqTransport transport)
    {
        _transports.Add(transport);
        return transport;
    }
}
