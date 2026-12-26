using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Discovery;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Tests.Engine;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Discovery;

/// <summary>
/// Discovery announcements, heartbeats, the discovered-node table and the passive observer: the
/// acceptance criteria of T21.
/// </summary>
public sealed class DiscoveryTests
{
    private static readonly string Incarnation = RaftNode.IncarnationOf(ThreeVoters);

    [Fact]
    public async Task Observer_sees_every_node_and_is_never_counted_as_one()
    {
        await using var kit = new NodeTestKit();
        var observerTransport = new CountingTransport(new InMemoryTransport(kit.Hub));
        await using var observer = await DiscoveryObserver.StartAsync(
            NodeTestKit.Cluster, observerTransport, kit.Time, cancellationToken: TestContext.Current.CancellationToken);
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: 10 + i, configure: b => b.WithMetadata("zone", $"z{i}"));
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "the nodes elect a leader");
        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval * 2);
        var leader = kit.Leaders.Single();

        observer.Nodes.Select(n => n.Id).Should().Equal([A, B, C], "the observer hears every node, ordered by id");
        observer.Nodes.Should().AllSatisfy(n =>
        {
            n.Incarnation.Should().Be(Incarnation);
            n.Term.Should().Be(leader.Term);
            n.IsLeader.Should().Be(n.Id == leader.Id);
            n.LibraryVersion.Should().NotBeNullOrEmpty();
            n.StartedAt.Should().Be(T0);
            n.Metadata.Should().ContainKey("zone");
            n.LastSeen.Should().BeAfter(n.FirstSeen);
        });
        observer.Nodes.Select(n => n.Metadata["zone"]).Should().Equal("z0", "z1", "z2");

        observerTransport.SentCount.Should().Be(0, "an observer never sends");
        kit.Nodes.Should().AllSatisfy(node =>
        {
            node.DiscoveredNodes.Select(n => n.Id).Should().BeEquivalentTo(
                new[] { A, B, C }.Where(id => id != node.Id),
                "a node lists the other nodes, never itself or the observer");
            node.Configuration.Should().BeEquivalentTo(ThreeVoters, "discovery never changes the configuration");
        });
    }

    [Fact]
    public async Task Node_announces_on_start_and_sends_a_heartbeat_every_interval()
    {
        await using var kit = new NodeTestKit();
        var peer = await kit.StartPeerAsync(B);
        var node = await kit.StartAsync(A, ThreeVoters);

        await kit.SettleAsync();
        peer.Discovery.Select(e => e.Type).Should().Equal(MessageType.Announce, MessageType.Heartbeat);

        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval * 3);

        peer.Discovery.Should().AllSatisfy(e =>
        {
            e.From.Should().Be(A);
            e.IsBroadcast.Should().BeTrue();
            e.Incarnation.Should().Be(Incarnation);
        });
        peer.Discovery.Count(e => e.Type == MessageType.Announce).Should().Be(1, "nothing new was heard, so the node does not announce again");
        peer.Discovery.Count(e => e.Type == MessageType.Heartbeat).Should().Be(4, "one heartbeat on start and one per interval");
        node.DiscoveredNodes.Should().BeEmpty("the scripted peer has sent nothing on the control channel");
    }

    [Fact]
    public async Task Node_announces_again_once_after_hearing_new_nodes()
    {
        await using var kit = new NodeTestKit();
        var peer = await kit.StartPeerAsync(B);
        var other = await kit.StartPeerAsync(C);
        var node = await kit.StartAsync(A, ThreeVoters);
        await kit.SettleAsync();

        var heartbeat = new Heartbeat(IsLeader: false, [], [], []);
        await peer.BroadcastAsync(0, heartbeat, Incarnation);
        await other.BroadcastAsync(0, heartbeat, Incarnation);
        await NodeTestKit.EventuallyAsync(() => node.DiscoveredNodes.Count == 2, "the node records both peers");

        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval * 2);
        peer.Discovery.Count(e => e.Type == MessageType.Announce).Should().Be(2, "two new nodes cause one more announce, with the next heartbeat");

        await peer.BroadcastAsync(0, heartbeat, Incarnation);
        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval * 2);
        peer.Discovery.Count(e => e.Type == MessageType.Announce).Should().Be(2, "a known node causes no announce");
    }

    [Fact]
    public async Task Table_keeps_what_a_node_announced_and_when_it_was_last_heard()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, ThreeVoters);
        var peer = await kit.StartPeerAsync(B);
        var announce = new Announce("9.9.9", T0.AddDays(-1), ImmutableDictionary<string, string>.Empty.Add("host", "h1"), []);

        await peer.BroadcastAsync(3, announce, "other");
        await NodeTestKit.EventuallyAsync(() => node.DiscoveredNodes.Count == 1, "the announce is recorded");
        var first = node.DiscoveredNodes.Single();

        kit.Time.Advance(TimeSpan.FromSeconds(5));
        await peer.BroadcastAsync(4, new Heartbeat(IsLeader: true, [], [], []), "other");
        await NodeTestKit.EventuallyAsync(() => node.DiscoveredNodes.Single().Term == 4, "the heartbeat is recorded");
        var latest = node.DiscoveredNodes.Single();

        latest.Should().BeEquivalentTo(new
        {
            Id = B,
            Incarnation = "other",
            IsLeader = true,
            LibraryVersion = "9.9.9",
            StartedAt = (DateTimeOffset?)T0.AddDays(-1),
            FirstSeen = first.LastSeen,
            LastSeen = first.LastSeen + TimeSpan.FromSeconds(5),
        });
        latest.Metadata.Should().Equal(announce.Metadata);
    }

    [Fact]
    public async Task Discovery_heartbeat_waits_for_the_term_to_be_stored()
    {
        await using var kit = new NodeTestKit();
        var storage = new GatedStorage();
        var node = await kit.StartAsync(A, ThreeVoters, storage);
        var candidate = await kit.StartPeerAsync(B);
        await kit.SettleAsync();
        storage.Block();

        await candidate.SendAsync(A, 5, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), Incarnation);
        await NodeTestKit.EventuallyAsync(() => node.Term == 5, "the node adopts the candidate's term at once");
        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval * 2);
        candidate.Discovery.Should().NotContain(e => e.Term == 5, "a heartbeat reveals the term, which is not stored yet");

        storage.Release();
        await NodeTestKit.EventuallyAsync(
            () => candidate.Discovery.Any(e => e.Term == 5 && e.Type == MessageType.Heartbeat),
            "the held heartbeat leaves once the term is stored, without waiting for the next interval");
    }

    [Fact]
    public async Task Observer_ignores_messages_that_are_not_discovery_broadcasts()
    {
        await using var kit = new NodeTestKit();
        await using var observer = await DiscoveryObserver.StartAsync(
            NodeTestKit.Cluster, new InMemoryTransport(kit.Hub), kit.Time, cancellationToken: TestContext.Current.CancellationToken);
        var peer = await kit.StartPeerAsync(B);

        await peer.SendAsync(observer.Id, 1, new Heartbeat(IsLeader: true, [], [], []), Incarnation);
        await peer.BroadcastAsync(1, new Leave(), Incarnation);
        await peer.BroadcastAsync(1, new Heartbeat(IsLeader: false, [], [], []), Incarnation);

        await NodeTestKit.EventuallyAsync(() => observer.Nodes.Count == 1, "the broadcast heartbeat is recorded");
        await kit.SettleAsync();
        observer.Nodes.Single().IsLeader.Should().BeFalse("only the broadcast heartbeat counts");
        observer.ClusterName.Should().Be(NodeTestKit.Cluster);
    }

    [Fact]
    public async Task Observer_disposes_its_transport_when_the_start_fails()
    {
        var transport = new CountingTransport(new FailingStartTransport());

        var start = () => DiscoveryObserver.StartAsync("test", transport, cancellationToken: TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>();
        transport.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Node_retries_an_announce_the_transport_failed_to_send()
    {
        await using var kit = new NodeTestKit();
        var peer = await kit.StartPeerAsync(B);
        await kit.StartAsync(A, ThreeVoters, configure: b => b.UseTransport(
            new CountingTransport(new InMemoryTransport(kit.Hub)) { FailBroadcasts = 1 }));

        await kit.SettleAsync();
        peer.Discovery.Select(e => e.Type).Should().Equal([MessageType.Heartbeat], "the first Announce failed");

        await kit.RunForAsync(Timing.DiscoveryHeartbeatInterval);
        peer.Discovery.Count(e => e.Type == MessageType.Announce).Should().Be(1, "the next round sends the Announce again");
    }

    [Fact]
    public async Task Table_drops_the_node_heard_longest_ago_when_full()
    {
        var time = new FakeTimeProvider(T0);
        var table = new DiscoveryTable(time, NullLogger.Instance, capacity: 3);

        foreach (var id in new[] { A, B, C })
        {
            table.Observe(DiscoveryEnvelope(id, new Heartbeat(IsLeader: false, [], [], [])));
            time.Advance(TimeSpan.FromSeconds(1));
        }

        table.Observe(DiscoveryEnvelope(A, new Heartbeat(IsLeader: false, [], [], [])));
        table.Observe(DiscoveryEnvelope(D, new Heartbeat(IsLeader: false, [], [], []))).Should().BeTrue();

        table.Nodes.Select(n => n.Id).Should().Equal([A, C, D], "B was heard longest ago");
    }

    [Fact]
    public void Table_ignores_an_announce_over_the_limits()
    {
        var table = new DiscoveryTable(new FakeTimeProvider(T0), NullLogger.Instance);
        var tooMany = Enumerable.Range(0, DiscoveryTable.MaxMetadataEntries + 1).ToImmutableDictionary(i => $"k{i}", _ => "v");
        var tooLong = ImmutableDictionary<string, string>.Empty.Add("k", new string('v', DiscoveryTable.MaxMetadataLength));

        table.Observe(DiscoveryEnvelope(A, new Announce("1.0", T0, tooMany, []))).Should().BeFalse();
        table.Observe(DiscoveryEnvelope(B, new Announce("1.0", T0, tooLong, []))).Should().BeFalse();
        table.Observe(DiscoveryEnvelope(C, new Announce(new string('1', DiscoveryTable.MaxLibraryVersionLength + 1), T0, ImmutableDictionary<string, string>.Empty, []))).Should().BeFalse();
        table.Nodes.Should().BeEmpty();

        var fits = Enumerable.Range(0, DiscoveryTable.MaxMetadataEntries).ToImmutableDictionary(i => $"k{i}", _ => "v");
        table.Observe(DiscoveryEnvelope(D, new Announce("1.0", T0, fits, []))).Should().BeTrue();
    }

    [Fact]
    public void Table_ignores_an_announce_with_a_null_metadata_value()
    {
        var table = new DiscoveryTable(new FakeTimeProvider(T0), NullLogger.Instance);
        var json = $$$"""{"v":"1.0","cluster":"test","from":"{{{D}}}","type":"Announce","term":1,"incarnation":"","body":{"libraryVersion":"1.0","startedAt":"2026-01-01T00:00:00+00:00","metadata":{"zone":null},"proposedSet":[]}}""";
        var announce = JsonMessageSerializer.Default.Deserialize(Encoding.UTF8.GetBytes(json));

        table.Observe(announce).Should().BeFalse("a hostile announce must not throw");

        table.Nodes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Table_ignores_a_message_with_an_incarnation_over_the_limit(bool announce)
    {
        var table = new DiscoveryTable(new FakeTimeProvider(T0), NullLogger.Instance);
        MessageBody body = announce
            ? new Announce("1.0", T0, ImmutableDictionary<string, string>.Empty, [])
            : new RaftMq.Messages.Heartbeat(false, [], [], []);
        Envelope WithIncarnation(int length) =>
            new(ProtocolVersion.Current, NodeTestKit.Cluster, D, null, 1, new string('a', length), body);

        table.Observe(WithIncarnation(DiscoveryTable.MaxIncarnationLength + 1)).Should().BeFalse();
        table.Nodes.Should().BeEmpty();

        table.Observe(WithIncarnation(DiscoveryTable.MaxIncarnationLength)).Should().BeTrue();
    }

    [Fact]
    public void Builder_rejects_metadata_over_the_limits()
    {
        var builder = new RaftNodeBuilder("test");
        for (var i = 0; i < DiscoveryTable.MaxMetadataEntries; i++)
        {
            builder.WithMetadata($"k{i}", "v");
        }

        builder.Invoking(b => b.WithMetadata("one-more", "v")).Should().Throw<ArgumentException>();
        builder.Invoking(b => b.WithMetadata("k0", new string('v', DiscoveryTable.MaxMetadataLength))).Should().Throw<ArgumentException>();
        builder.Invoking(b => b.WithMetadata("k0", "replaced")).Should().NotThrow("replacing a key adds nothing");
    }

    [Fact]
    public void Builder_rejects_invalid_metadata()
    {
        var builder = new RaftNodeBuilder("test");

        builder.Invoking(b => b.WithMetadata("", "v")).Should().Throw<ArgumentException>();
        builder.Invoking(b => b.WithMetadata(null!, "v")).Should().Throw<ArgumentNullException>();
        builder.Invoking(b => b.WithMetadata("k", null!)).Should().Throw<ArgumentNullException>();
    }

    private static Envelope DiscoveryEnvelope(NodeId from, MessageBody body) =>
        new(ProtocolVersion.Current, NodeTestKit.Cluster, from, null, 1, Incarnation, body);

    /// <summary>
    /// Counts what a transport sends, and whether it was disposed.
    /// </summary>
    private sealed class CountingTransport(ITransport inner) : ITransport
    {
        private int _sent;

        public event EventHandler<TransportState>? StateChanged
        {
            add => inner.StateChanged += value;
            remove => inner.StateChanged -= value;
        }

        public int SentCount => Volatile.Read(ref _sent);

        public bool Disposed { get; private set; }

        /// <summary>
        /// Gets or sets how many of the next broadcasts throw. Used from the node's loop only.
        /// </summary>
        public int FailBroadcasts { get; set; }

        public int MaxMessageSize => inner.MaxMessageSize;

        public TransportState State => inner.State;

        public Task StartAsync(TransportContext context, CancellationToken ct) => inner.StartAsync(context, ct);

        public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            Interlocked.Increment(ref _sent);
            return inner.SendAsync(recipient, payload, ct);
        }

        public ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            if (FailBroadcasts > 0)
            {
                FailBroadcasts--;
                throw new InvalidOperationException("The broker refused the message.");
            }

            Interlocked.Increment(ref _sent);
            return inner.BroadcastAsync(payload, ct);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return inner.DisposeAsync();
        }
    }

    private sealed class FailingStartTransport : ITransport
    {
        public event EventHandler<TransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public int MaxMessageSize => 1024;

        public TransportState State => TransportState.NotStarted;

        public Task StartAsync(TransportContext context, CancellationToken ct) =>
            throw new InvalidOperationException("The broker is down.");

        public ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct) => default;

        public ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct) => default;

        public ValueTask DisposeAsync() => default;
    }
}
