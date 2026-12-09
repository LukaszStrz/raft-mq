using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Transport.InMemory;

public sealed class FaultInjectionTests
{
    private const int Sentinel = -1;

    private static readonly NodeId A = NodeId.Parse("00000000000000000000000000000001");
    private static readonly NodeId B = NodeId.Parse("00000000000000000000000000000002");
    private static readonly NodeId C = NodeId.Parse("00000000000000000000000000000003");

    private static readonly FaultPolicy Noisy = new()
    {
        LossProbability = 0.2,
        DuplicateProbability = 0.2,
        ReorderProbability = 0.3,
        MinDelay = TimeSpan.FromMilliseconds(1),
        MaxDelay = TimeSpan.FromMilliseconds(50),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Same_seed_gives_the_same_delivery_sequence()
    {
        var first = await RunNoisyScenarioAsync(seed: 42);
        var second = await RunNoisyScenarioAsync(seed: 42);
        var other = await RunNoisyScenarioAsync(seed: 7);

        second.Should().BeEquivalentTo(first, o => o.WithStrictOrdering());
        other.Should().NotBeEquivalentTo(first, o => o.WithStrictOrdering());

        // The scenario really exercises every fault: something was lost, duplicated and reordered.
        var all = first.Values.SelectMany(v => v).ToList();
        all.Should().HaveCountLessThan(400, "some messages were lost").And.OnlyContain(i => i >= 0);
        first.Values.Should().Contain(v => v.Count != v.Distinct().Count(), "some messages were duplicated");
        first.Values.Should().Contain(v => !v.SequenceEqual(v.Order()), "some messages were reordered");
    }

    [Fact]
    public async Task Fault_free_hub_never_draws_from_the_random()
    {
        var random = new CountingRandom();
        var hub = new InMemoryTransportHub(TimeProvider.System, random);
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        await cluster.Send(A, B, 1);
        await cluster.Broadcast(A, 2);

        await cluster.WaitForAsync(B, 2);
        random.Draws.Should().Be(0);
        hub.LostMessageCount.Should().Be(0);
    }

    [Fact]
    public async Task Certain_loss_loses_every_message_and_counts_it()
    {
        var hub = new InMemoryTransportHub(new FakeTimeProvider(), new Random(1))
        {
            Faults = new FaultPolicy { LossProbability = 1 },
        };
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        await cluster.Send(A, B, 1);
        await cluster.Broadcast(A, 2);

        hub.LostMessageCount.Should().Be(3, "one send and a broadcast to two nodes");
        await cluster.FlushAsync();
        cluster.Received(B).Should().BeEmpty();
        cluster.Received(A).Should().BeEmpty();
    }

    [Fact]
    public async Task Certain_duplication_delivers_every_message_twice()
    {
        var hub = new InMemoryTransportHub(new FakeTimeProvider(), new Random(1))
        {
            Faults = new FaultPolicy { DuplicateProbability = 1 },
        };
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        await cluster.Send(A, B, 1);
        await cluster.Send(A, B, 2);

        await cluster.FlushAsync();
        cluster.Received(B).Should().Equal(1, 1, 2, 2);
    }

    [Fact]
    public async Task Delayed_message_arrives_only_when_its_time_comes()
    {
        var time = new FakeTimeProvider();
        var hub = new InMemoryTransportHub(time, new Random(1))
        {
            Faults = new FaultPolicy { MinDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(1) },
        };
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        await cluster.Send(A, B, 1);
        time.Advance(TimeSpan.FromMilliseconds(999));
        await Task.Delay(100, Ct);
        cluster.Received(B).Should().BeEmpty();

        time.Advance(TimeSpan.FromMilliseconds(1));
        await cluster.WaitForAsync(B, 1);
    }

    [Fact]
    public async Task Delays_keep_each_link_in_order_unless_reordering_is_on()
    {
        var inOrder = await RunDelayedAsync(reorderProbability: 0);
        var reordered = await RunDelayedAsync(reorderProbability: 1);

        inOrder.Should().Equal(Enumerable.Range(0, 50));
        reordered.Should().BeEquivalentTo(Enumerable.Range(0, 50)).And.NotEqual(Enumerable.Range(0, 50));

        static async Task<List<int>> RunDelayedAsync(double reorderProbability)
        {
            var time = new FakeTimeProvider();
            var hub = new InMemoryTransportHub(time, new Random(3))
            {
                Faults = new FaultPolicy
                {
                    MaxDelay = TimeSpan.FromMilliseconds(100),
                    ReorderProbability = reorderProbability,
                },
            };
            await using var cluster = await TestCluster.StartAsync(hub, A, B);
            for (var i = 0; i < 50; i++)
            {
                await cluster.Send(A, B, i);
            }

            time.Advance(TimeSpan.FromSeconds(1));
            await cluster.FlushAsync();
            return cluster.Received(B);
        }
    }

    [Fact]
    public async Task Symmetric_partition_cuts_both_directions_until_healed()
    {
        var hub = new InMemoryTransportHub();
        await using var cluster = await TestCluster.StartAsync(hub, A, B, C);

        hub.Partition([A], [B, C]);
        await cluster.Send(A, B, 1);
        await cluster.Send(B, A, 2);
        await cluster.Broadcast(C, 3);
        await cluster.Send(B, C, 4);

        await cluster.WaitForAsync(C, 4);
        await cluster.WaitForAsync(B, 3);
        cluster.Received(A).Should().BeEmpty();
        cluster.Received(B).Should().Equal(3);
        hub.LostMessageCount.Should().Be(3);

        hub.HealPartitions();
        await cluster.Send(A, B, 5);
        await cluster.Send(B, A, 6);
        await cluster.WaitForAsync(B, 5);
        await cluster.WaitForAsync(A, 6);
    }

    [Fact]
    public async Task One_way_block_cuts_only_one_direction()
    {
        var hub = new InMemoryTransportHub();
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        hub.BlockLink(A, B);
        await cluster.Send(A, B, 1);
        await cluster.Send(B, A, 2);
        await cluster.WaitForAsync(A, 2);

        hub.UnblockLink(A, B);
        await cluster.Send(A, B, 3);
        await cluster.WaitForAsync(B, 3);
        cluster.Received(B).Should().Equal(3);
        hub.LostMessageCount.Should().Be(1);
    }

    [Fact]
    public async Task Partition_loses_messages_already_in_flight()
    {
        var time = new FakeTimeProvider();
        var hub = new InMemoryTransportHub(time, new Random(1))
        {
            Faults = new FaultPolicy { MinDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(1) },
        };
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        await cluster.Send(A, B, 1);
        hub.Partition([A], [B]);
        time.Advance(TimeSpan.FromSeconds(1));
        hub.HealPartitions();

        await cluster.FlushAsync();
        cluster.Received(B).Should().BeEmpty();
        hub.LostMessageCount.Should().Be(1);
    }

    [Fact]
    public async Task Paused_node_receives_queued_messages_in_order_after_resume()
    {
        var hub = new InMemoryTransportHub();
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        hub.PauseNode(B);
        await cluster.Send(A, B, 1);
        await cluster.Broadcast(A, 2);
        await cluster.WaitForAsync(A, 2);
        await Task.Delay(100, Ct);
        cluster.Received(B).Should().BeEmpty();

        hub.ResumeNode(B);
        await cluster.WaitForAsync(B, 2);
        cluster.Received(B).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Pause_applies_to_a_node_started_later_and_dispose_does_not_hang()
    {
        var hub = new InMemoryTransportHub();
        hub.PauseNode(B);
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        await cluster.Send(A, B, 1);
        await Task.Delay(100, Ct);
        cluster.Received(B).Should().BeEmpty();

        var dispose = cluster.Transport(B).DisposeAsync().AsTask();
        (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10), Ct))).Should().BeSameAs(dispose);
        cluster.Received(B).Should().BeEmpty();
    }

    [Fact]
    public async Task Stopped_inbox_ignores_a_late_pause()
    {
        // The hub can pause an inbox that is stopping but not yet unregistered; that must not
        // re-block a pump that StopAsync has already woken.
        var inbox = new InMemoryInbox(new InMemoryTransportHub(), _ => ValueTask.CompletedTask);
        inbox.Start();
        inbox.Pause();

        var stop = inbox.StopAsync();
        inbox.Pause();

        inbox.IsPaused.Should().BeFalse();
        (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(10), Ct))).Should().BeSameAs(stop);
    }

    [Fact]
    public async Task Long_delays_under_steady_traffic_keep_each_link_in_order()
    {
        // The schedule never fully drains here, so link order must survive pruning of delivered tails.
        var time = new FakeTimeProvider();
        var hub = new InMemoryTransportHub(time, new Random(5))
        {
            Faults = new FaultPolicy { MinDelay = TimeSpan.FromMilliseconds(10), MaxDelay = TimeSpan.FromMilliseconds(200) },
        };
        await using var cluster = await TestCluster.StartAsync(hub, A, B);

        for (var i = 0; i < 300; i++)
        {
            await cluster.Send(A, B, i);
            time.Advance(TimeSpan.FromMilliseconds(3));
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await cluster.FlushAsync();
        cluster.Received(B).Should().Equal(Enumerable.Range(0, 300));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void Policy_rejects_probabilities_outside_zero_to_one(double value)
    {
        FluentActions.Invoking(() => new FaultPolicy { LossProbability = value })
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(FaultPolicy.LossProbability));
        FluentActions.Invoking(() => new FaultPolicy { DuplicateProbability = value })
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new FaultPolicy { ReorderProbability = value })
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Policy_rejects_negative_delays_and_hub_rejects_max_below_min()
    {
        FluentActions.Invoking(() => new FaultPolicy { MinDelay = TimeSpan.FromTicks(-1) })
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(FaultPolicy.MinDelay));
        FluentActions.Invoking(() => new FaultPolicy { MaxDelay = TimeSpan.FromTicks(-1) })
            .Should().Throw<ArgumentOutOfRangeException>();

        var hub = new InMemoryTransportHub();
        var inverted = new FaultPolicy { MinDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(1) };
        FluentActions.Invoking(() => hub.Faults = inverted).Should().Throw<ArgumentException>();
        hub.Faults.Should().BeSameAs(FaultPolicy.None);
    }

    [Fact]
    public void None_is_fault_free_and_any_fault_is_not()
    {
        FaultPolicy.None.IsFaultFree.Should().BeTrue();
        (FaultPolicy.None with { ReorderProbability = 1 }).IsFaultFree.Should().BeTrue("reordering needs a delay");
        (FaultPolicy.None with { LossProbability = 0.01 }).IsFaultFree.Should().BeFalse();
        (FaultPolicy.None with { DuplicateProbability = 0.01 }).IsFaultFree.Should().BeFalse();
        (FaultPolicy.None with { MaxDelay = TimeSpan.FromTicks(1) }).IsFaultFree.Should().BeFalse();
    }

    [Fact]
    public void Hub_constructor_rejects_null_clock_and_random()
    {
        FluentActions.Invoking(() => new InMemoryTransportHub(null!, new Random()))
            .Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new InMemoryTransportHub(TimeProvider.System, null!))
            .Should().Throw<ArgumentNullException>();
    }

    // Node A sends 200 messages, a third of them broadcasts, while the fake clock moves forward
    // in steps. Returns what each node received, in delivery order.
    private static async Task<Dictionary<NodeId, List<int>>> RunNoisyScenarioAsync(int seed)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var hub = new InMemoryTransportHub(time, new Random(seed)) { Faults = Noisy };
        await using var cluster = await TestCluster.StartAsync(hub, A, B, C);

        for (var i = 0; i < 200; i++)
        {
            if (i % 3 == 0)
            {
                await cluster.Broadcast(A, i);
            }
            else
            {
                await cluster.Send(A, i % 3 == 1 ? B : C, i);
            }

            if (i % 10 == 9)
            {
                time.Advance(TimeSpan.FromMilliseconds(7));
            }
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await cluster.FlushAsync();
        return new[] { A, B, C }.ToDictionary(n => n, cluster.Received);
    }

    private sealed class TestCluster : IAsyncDisposable
    {
        private readonly InMemoryTransportHub _hub;
        private readonly Dictionary<NodeId, InMemoryTransport> _transports = [];
        private readonly Dictionary<NodeId, ConcurrentQueue<int>> _received = [];

        private TestCluster(InMemoryTransportHub hub) => _hub = hub;

        public static async Task<TestCluster> StartAsync(InMemoryTransportHub hub, params NodeId[] nodes)
        {
            var cluster = new TestCluster(hub);
            var name = "faults-" + Guid.NewGuid().ToString("N");
            foreach (var node in nodes)
            {
                var received = new ConcurrentQueue<int>();
                var transport = new InMemoryTransport(hub);
                cluster._received[node] = received;
                cluster._transports[node] = transport;
                await transport.StartAsync(
                    new TransportContext(name, node, m =>
                    {
                        received.Enqueue(BinaryPrimitives.ReadInt32LittleEndian(m.Payload.Span));
                        return ValueTask.CompletedTask;
                    }),
                    Ct);
            }

            return cluster;
        }

        public InMemoryTransport Transport(NodeId node) => _transports[node];

        public List<int> Received(NodeId node) => _received[node].Where(i => i != Sentinel).ToList();

        public ValueTask Send(NodeId from, NodeId to, int value) =>
            _transports[from].SendAsync(to, Encode(value), Ct);

        public ValueTask Broadcast(NodeId from, int value) =>
            _transports[from].BroadcastAsync(Encode(value), Ct);

        public async Task WaitForAsync(NodeId node, int value)
        {
            var watch = Stopwatch.StartNew();
            while (!_received[node].Contains(value))
            {
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), $"node {node} should receive {value}");
                await Task.Delay(5, Ct);
            }
        }

        // Turns faults off and sends a sentinel to every node over a healed network. Inboxes are
        // FIFO, so once a node has the sentinel it has every message posted before it.
        public async Task FlushAsync()
        {
            _hub.Faults = FaultPolicy.None;
            _hub.HealPartitions();
            var sender = _transports.Keys.First();
            foreach (var node in _transports.Keys)
            {
                await Send(sender, node, Sentinel);
                await WaitForAsync(node, Sentinel);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var transport in _transports.Values)
            {
                await transport.DisposeAsync();
            }
        }

        private static byte[] Encode(int value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            return bytes;
        }
    }

    private sealed class CountingRandom : Random
    {
        public int Draws { get; private set; }

        public override double NextDouble()
        {
            Draws++;
            return base.NextDouble();
        }

        protected override double Sample()
        {
            Draws++;
            return base.Sample();
        }
    }
}
