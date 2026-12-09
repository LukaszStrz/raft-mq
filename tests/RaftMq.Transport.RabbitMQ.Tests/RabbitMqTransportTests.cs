using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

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
