using System.Collections.Concurrent;
using System.Diagnostics;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Transport.InMemory;

public sealed class InMemoryTransportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Hub_defaults_match_the_RabbitMQ_message_size()
    {
        var hub = new InMemoryTransportHub();

        hub.MaxMessageSize.Should().Be(16 * 1024 * 1024);
        hub.InboxCapacity.Should().Be(InMemoryTransportHub.DefaultInboxCapacity);
        new InMemoryTransport(hub).MaxMessageSize.Should().Be(hub.MaxMessageSize);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Hub_rejects_limits_below_one(int maxMessageSize, int inboxCapacity)
    {
        var create = () => new InMemoryTransportHub(maxMessageSize, inboxCapacity);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Default_constructor_uses_the_shared_hub()
    {
        var cluster = NewCluster();
        await using var viaShared = new InMemoryTransport(InMemoryTransportHub.Shared);
        await using var viaDefault = new InMemoryTransport();
        var received = new ConcurrentQueue<byte[]>();
        var id = NodeId.New();
        await viaShared.StartAsync(new TransportContext(cluster, id, Record(received)), Ct);
        await viaDefault.StartAsync(new TransportContext(cluster, NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        await viaDefault.SendAsync(id, new byte[] { 7 }, Ct);

        await WaitUntilAsync(() => !received.IsEmpty);
    }

    [Fact]
    public async Task Transports_on_different_hubs_do_not_reach_each_other()
    {
        var cluster = NewCluster();
        await using var a = new InMemoryTransport(new InMemoryTransportHub());
        await using var b = new InMemoryTransport(new InMemoryTransportHub());
        var received = new ConcurrentQueue<byte[]>();
        var id = NodeId.New();
        await a.StartAsync(new TransportContext(cluster, id, Record(received)), Ct);

        // The same node id on another hub is not a duplicate.
        await b.StartAsync(new TransportContext(cluster, id, _ => ValueTask.CompletedTask), Ct);
        await b.BroadcastAsync(new byte[] { 1 }, Ct);
        await b.SendAsync(id, new byte[] { 2 }, Ct);
        await Task.Delay(100, Ct);

        received.Should().BeEmpty();
    }

    [Fact]
    public async Task Oversized_payload_is_dropped_and_counted()
    {
        var hub = new InMemoryTransportHub(maxMessageSize: 4, inboxCapacity: 16);
        await using var transport = new InMemoryTransport(hub);
        var received = new ConcurrentQueue<byte[]>();
        var id = NodeId.New();
        await transport.StartAsync(new TransportContext(NewCluster(), id, Record(received)), Ct);

        await transport.SendAsync(id, new byte[5], Ct);
        await transport.BroadcastAsync(new byte[5], Ct);
        await transport.SendAsync(id, new byte[4], Ct);

        await WaitUntilAsync(() => !received.IsEmpty);
        received.Should().ContainSingle().Which.Should().HaveCount(4);
        hub.DroppedMessageCount.Should().Be(2);
    }

    [Fact]
    public async Task Full_inbox_drops_new_messages_and_counts_them()
    {
        var hub = new InMemoryTransportHub(InMemoryTransportHub.DefaultMaxMessageSize, inboxCapacity: 2);
        await using var receiver = new InMemoryTransport(hub);
        await using var sender = new InMemoryTransport(hub);
        var cluster = NewCluster();
        var id = NodeId.New();
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        var received = new ConcurrentQueue<byte>();
        await receiver.StartAsync(new TransportContext(cluster, id, async m =>
        {
            received.Enqueue(m.Payload.Span[0]);
            entered.Release();
            await release.WaitAsync(Ct);
        }), Ct);
        await sender.StartAsync(new TransportContext(cluster, NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        // Message 0 is taken by the callback, 1 and 2 fill the inbox, 3 and 4 are dropped.
        await sender.SendAsync(id, new byte[] { 0 }, Ct);
        (await entered.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().BeTrue();
        for (byte i = 1; i <= 4; i++)
        {
            await sender.SendAsync(id, new[] { i }, Ct);
        }

        hub.DroppedMessageCount.Should().Be(2);
        release.Release(10);
        await WaitUntilAsync(() => received.Count == 3);
        received.Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task Oversized_payload_for_a_node_that_is_not_live_is_not_counted()
    {
        var hub = new InMemoryTransportHub(maxMessageSize: 4, inboxCapacity: 16);
        await using var transport = new InMemoryTransport(hub);
        await transport.StartAsync(new TransportContext(NewCluster(), NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        await transport.SendAsync(NodeId.New(), new byte[5], Ct);

        hub.DroppedMessageCount.Should().Be(0);
    }

    [Fact]
    public async Task Throwing_callback_does_not_stop_delivery_and_is_counted()
    {
        var hub = new InMemoryTransportHub();
        await using var transport = new InMemoryTransport(hub);
        var calls = 0;
        var id = NodeId.New();
        await transport.StartAsync(new TransportContext(NewCluster(), id, _ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("handler bug");
        }), Ct);

        await transport.SendAsync(id, new byte[] { 1 }, Ct);
        await transport.SendAsync(id, new byte[] { 2 }, Ct);

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2);
        await WaitUntilAsync(() => hub.FailedCallbackCount == 2);
    }

    [Fact]
    public async Task Throwing_StateChanged_handler_does_not_fail_start()
    {
        await using var transport = new InMemoryTransport(new InMemoryTransportHub());
        transport.StateChanged += (_, _) => throw new InvalidOperationException("handler bug");

        await transport.StartAsync(new TransportContext(NewCluster(), NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        transport.State.Should().Be(TransportState.Connected);
    }

    [Fact]
    public async Task Send_before_start_throws()
    {
        await using var transport = new InMemoryTransport(new InMemoryTransportHub());

        var send = async () => await transport.SendAsync(NodeId.New(), new byte[] { 1 }, Ct);
        var broadcast = async () => await transport.BroadcastAsync(new byte[] { 1 }, Ct);

        await send.Should().ThrowAsync<InvalidOperationException>();
        await broadcast.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Starting_twice_throws()
    {
        await using var transport = new InMemoryTransport(new InMemoryTransportHub());
        await transport.StartAsync(new TransportContext(NewCluster(), NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        var again = () => transport.StartAsync(new TransportContext(NewCluster(), NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        await again.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Start_rejects_an_empty_cluster_name_or_node_id()
    {
        await using var transport = new InMemoryTransport(new InMemoryTransportHub());

        var emptyCluster = () => transport.StartAsync(new TransportContext("", NodeId.New(), _ => ValueTask.CompletedTask), Ct);
        var emptyNode = () => transport.StartAsync(new TransportContext("c", default, _ => ValueTask.CompletedTask), Ct);

        await emptyCluster.Should().ThrowAsync<ArgumentException>();
        await emptyNode.Should().ThrowAsync<ArgumentException>();
        transport.State.Should().Be(TransportState.NotStarted);
    }

    [Fact]
    public async Task After_dispose_sends_are_dropped_start_throws_and_nothing_is_delivered()
    {
        var hub = new InMemoryTransportHub();
        var cluster = NewCluster();
        var transport = new InMemoryTransport(hub);
        await using var other = new InMemoryTransport(hub);
        var received = new ConcurrentQueue<byte[]>();
        var id = NodeId.New();
        await transport.StartAsync(new TransportContext(cluster, id, Record(received)), Ct);
        await other.StartAsync(new TransportContext(cluster, NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        await transport.DisposeAsync();
        await transport.DisposeAsync();
        await transport.SendAsync(id, new byte[] { 1 }, Ct);
        await other.SendAsync(id, new byte[] { 2 }, Ct);
        await other.BroadcastAsync(new byte[] { 3 }, Ct);
        await Task.Delay(100, Ct);

        received.Should().BeEmpty();
        var start = () => transport.StartAsync(new TransportContext(cluster, id, _ => ValueTask.CompletedTask), Ct);
        await start.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Dispose_waits_for_the_callback_in_progress()
    {
        await using var transport = new InMemoryTransport(new InMemoryTransportHub());
        var id = NodeId.New();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await transport.StartAsync(new TransportContext(NewCluster(), id, async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }), Ct);
        await transport.SendAsync(id, new byte[] { 1 }, Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var dispose = transport.DisposeAsync().AsTask();
        await Task.Delay(50, Ct);
        dispose.IsCompleted.Should().BeFalse();

        release.SetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Dispose_reports_Faulted_and_raises_StateChanged()
    {
        var transport = new InMemoryTransport(new InMemoryTransportHub());
        var states = new ConcurrentQueue<TransportState>();
        transport.StateChanged += (_, state) => states.Enqueue(state);
        await transport.StartAsync(new TransportContext(NewCluster(), NodeId.New(), _ => ValueTask.CompletedTask), Ct);

        await transport.DisposeAsync();
        await transport.DisposeAsync();

        transport.State.Should().Be(TransportState.Faulted);
        states.Should().Equal(TransportState.Connected, TransportState.Faulted);
    }

    [Fact]
    public async Task Dispose_of_a_transport_that_never_started_keeps_NotStarted()
    {
        var transport = new InMemoryTransport(new InMemoryTransportHub());

        await transport.DisposeAsync();

        transport.State.Should().Be(TransportState.NotStarted);
    }

    [Fact]
    public async Task Dispose_from_inside_the_callback_does_not_deadlock()
    {
        var transport = new InMemoryTransport(new InMemoryTransportHub());
        var id = NodeId.New();
        var disposed = new TaskCompletionSource();
        var calls = 0;
        await transport.StartAsync(new TransportContext(NewCluster(), id, async _ =>
        {
            Interlocked.Increment(ref calls);
            await transport.DisposeAsync();
            disposed.TrySetResult();
        }), Ct);

        await transport.SendAsync(id, new byte[] { 1 }, Ct);
        await transport.SendAsync(id, new byte[] { 2 }, Ct);

        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Task.Delay(50, Ct);
        Volatile.Read(ref calls).Should().Be(1);
        transport.State.Should().Be(TransportState.Faulted);
    }

    [Fact]
    public async Task Hub_counts_messages_until_their_callback_returns()
    {
        var hub = new InMemoryTransportHub();
        var (transport, id, entered, release) = await StartBlockedAsync(hub);
        await using var _ = transport;

        for (byte i = 0; i < 3; i++)
        {
            await transport.SendAsync(id, new[] { i }, Ct);
        }

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        hub.UndeliveredCount.Should().Be(3);

        release.SetResult();
        await WaitUntilAsync(() => hub.UndeliveredCount == 0);
    }

    [Fact]
    public async Task Hub_stops_counting_the_messages_a_disposed_transport_drops()
    {
        var hub = new InMemoryTransportHub();
        var (transport, id, entered, release) = await StartBlockedAsync(hub);
        for (byte i = 0; i < 3; i++)
        {
            await transport.SendAsync(id, new[] { i }, Ct);
        }

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var disposing = transport.DisposeAsync();
        release.SetResult();
        await disposing;

        hub.UndeliveredCount.Should().Be(0);
    }

    private static async Task<(InMemoryTransport Transport, NodeId Id, TaskCompletionSource Entered, TaskCompletionSource Release)> StartBlockedAsync(InMemoryTransportHub hub)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new InMemoryTransport(hub);
        var id = NodeId.New();
        await transport.StartAsync(
            new TransportContext(NewCluster(), id, async _ =>
            {
                entered.TrySetResult();
                await release.Task;
            }),
            Ct);
        return (transport, id, entered, release);
    }

    private static string NewCluster() => "inmemory-" + Guid.NewGuid().ToString("N");

    private static Func<InboundMessage, ValueTask> Record(ConcurrentQueue<byte[]> received) => m =>
    {
        received.Enqueue(m.Payload.ToArray());
        return ValueTask.CompletedTask;
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
            await Task.Delay(10, Ct);
        }
    }
}
