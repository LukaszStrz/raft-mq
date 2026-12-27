using System.Globalization;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Transport;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// What a client that can publish to the cluster's exchanges, but is no node, can make a node hold.
/// Broker permissions keep such clients out; these bounds limit the damage when they don't.
/// </summary>
public sealed class RaftNodeHostilePublisherTests
{
    private static readonly NodeId Self = NodeId.Parse("ffffffffffffffffffffffffffffffff");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Flood_of_discovery_messages_does_not_grow_the_leaders_queue_without_bound(bool leave)
    {
        const int Excess = 500;
        await using var kit = new NodeTestKit();
        var transport = new InjectingTransport();
        var node = await StartLeaderAsync(kit, transport);

        // The loop waits for a slow broker while the messages arrive.
        transport.HoldBroadcasts();
        kit.Time.Advance(Timing.DiscoveryHeartbeatInterval);
        await NodeTestKit.EventuallyAsync(() => transport.IsHolding, "the loop broadcasts its discovery heartbeat");

        MessageBody body = leave ? new Leave() : new RaftMq.Messages.Heartbeat(false, [], [], []);
        var payload = Broadcast(B, RaftNode.IncarnationOf(node.Configuration), body);
        for (var i = 0; i < RaftNode.InboundCapacity + Excess; i++)
        {
            await transport.InjectAsync(payload);
        }

        node.DroppedMessageCount.Should().Be(Excess, "messages past the capacity are dropped");

        transport.ReleaseBroadcasts();
        await kit.SettleAsync();
        await transport.InjectAsync(payload);
        node.DroppedMessageCount.Should().Be(Excess, "the handled messages gave their places back");
        node.IsLeader.Should().BeTrue();
    }

    [Fact]
    public async Task Forged_leaders_of_other_clusters_are_recorded_only_up_to_a_limit()
    {
        await using var kit = new NodeTestKit();
        var transport = new InjectingTransport();
        var node = await StartLeaderAsync(kit, transport);
        var command = node.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => command.IsCompleted, Limit, "the command applies, so the cluster does not dissolve");
        await command;

        for (var i = 1; i <= RaftNode.MaxRecordedSplits + 5; i++)
        {
            var forged = NodeId.Parse(i.ToString("x32", CultureInfo.InvariantCulture));
            var incarnation = BootstrapHandshake.IncarnationOf([forged]);
            await transport.InjectAsync(Broadcast(forged, incarnation, new RaftMq.Messages.Heartbeat(true, [], [], [forged])));
            var expected = Math.Min(i, RaftNode.MaxRecordedSplits);
            await NodeTestKit.EventuallyAsync(() => node.GetStatus().SplitBootstrapIncarnations.Count == expected, "the split is recorded up to the limit");
            await kit.SettleAsync();
        }

        node.GetStatus().SplitBootstrapIncarnations.Should().HaveCount(RaftNode.MaxRecordedSplits);
        node.IsLeader.Should().BeTrue();
    }

    private static async Task<RaftNode> StartLeaderAsync(NodeTestKit kit, InjectingTransport transport)
    {
        var node = await kit.StartAsync(Self, new ClusterConfiguration([Self], [], []), configure: b => b.UseTransport(transport));
        await kit.RunUntilAsync(() => node.IsLeader && node.AppliedIndex >= 1, Limit, "a single voter leads");
        return node;
    }

    private static byte[] Broadcast(NodeId from, string incarnation, MessageBody body) =>
        JsonMessageSerializer.Default.Serialize(new Envelope(ProtocolVersion.Current, NodeTestKit.Cluster, from, null, 1, incarnation, body));

    /// <summary>
    /// A transport whose incoming messages the test hands to the node directly, and whose broadcasts,
    /// and with them the node's loop, the test can hold.
    /// </summary>
    private sealed class InjectingTransport : ITransport
    {
        private volatile TaskCompletionSource? _gate;
        private volatile bool _holding;
        private TransportContext? _context;

        public event EventHandler<TransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public bool IsHolding => _holding;

        public int MaxMessageSize => 1024 * 1024;

        public TransportState State => TransportState.Connected;

        public void HoldBroadcasts() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseBroadcasts() => _gate?.TrySetResult();

        public ValueTask InjectAsync(byte[] payload) => _context!.OnMessage(new InboundMessage(payload));

        public Task StartAsync(TransportContext context, CancellationToken ct)
        {
            _context = context;
            return Task.CompletedTask;
        }

        public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct) => default;

        public async ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            if (_gate is { } gate)
            {
                _holding = true;
                await gate.Task.WaitAsync(ct);
            }
        }

        public ValueTask DisposeAsync()
        {
            ReleaseBroadcasts();
            return default;
        }
    }
}
