using System.Threading.Channels;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace RaftMq.Samples.Node.Tests;

public sealed class PausableTransportTests
{
    private const string Cluster = "pause-test";

    [Fact]
    public async Task A_paused_switch_drops_messages_in_both_directions_until_resumed()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new InMemoryTransportHub();
        var network = new NetworkSwitch();
        var pausedId = NodeId.New();
        var otherId = NodeId.New();
        var pausedInbox = Channel.CreateUnbounded<byte>();
        var otherInbox = Channel.CreateUnbounded<byte>();
        await using var paused = network.Wrap(new InMemoryTransport(hub));
        await using var other = new InMemoryTransport(hub);
        await paused.StartAsync(Context(pausedId, pausedInbox), ct);
        await other.StartAsync(Context(otherId, otherInbox), ct);

        network.Pause();
        await paused.SendAsync(otherId, new byte[] { 1 }, ct);
        await paused.BroadcastAsync(new byte[] { 2 }, ct);
        await other.SendAsync(pausedId, new byte[] { 3 }, ct);
        await other.BroadcastAsync(new byte[] { 4 }, ct);
        await Task.Delay(200, ct);

        network.IsPaused.Should().BeTrue();
        Drain(otherInbox).Should().NotContain([1, 2], "the paused node's messages are dropped (a broadcast may reach its own sender)");
        Drain(pausedInbox).Should().BeEmpty();
        network.DroppedMessageCount.Should().Be(4);

        network.Resume();
        await paused.SendAsync(otherId, new byte[] { 5 }, ct);
        await other.SendAsync(pausedId, new byte[] { 6 }, ct);

        (await otherInbox.Reader.ReadAsync(ct)).Should().Be(5);
        (await pausedInbox.Reader.ReadAsync(ct)).Should().Be(6);
        network.DroppedMessageCount.Should().Be(4);
    }

    [Fact]
    public async Task The_wrapper_passes_through_size_and_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new InMemoryTransportHub(maxMessageSize: 1234, inboxCapacity: 16);
        await using var transport = new NetworkSwitch().Wrap(new InMemoryTransport(hub));
        var states = new List<TransportState>();
        transport.StateChanged += (_, state) => states.Add(state);

        transport.MaxMessageSize.Should().Be(1234);
        transport.State.Should().Be(TransportState.NotStarted);
        await transport.StartAsync(Context(NodeId.New(), Channel.CreateUnbounded<byte>()), ct);

        transport.State.Should().Be(TransportState.Connected);
        states.Should().Contain(TransportState.Connected);
    }

    private static List<byte> Drain(Channel<byte> inbox)
    {
        var received = new List<byte>();
        while (inbox.Reader.TryRead(out var value))
        {
            received.Add(value);
        }

        return received;
    }

    private static TransportContext Context(NodeId self, Channel<byte> inbox) =>
        new(Cluster, self, message =>
        {
            inbox.Writer.TryWrite(message.Payload.Span[0]);
            return ValueTask.CompletedTask;
        });
}
