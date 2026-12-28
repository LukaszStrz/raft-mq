using System.Text;
using RaftMq.Engine;
using RaftMq.Storage;
using RaftMq.Transport.InMemory;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Snapshot transfers while the cluster keeps taking writes (issue #154): one transfer takes longer
/// than the entries of <see cref="RaftReplicationOptions.SnapshotThresholdEntries"/> take to arrive.
/// </summary>
public sealed class SnapshotTransferUnderLoadTests
{
    private const int StateKeys = 40;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(50);

    // The state takes over 1,000 bytes, so a transfer takes tens of chunks of one round trip each,
    // and a snapshot falls due every five entries, one of which is written per clock step.
    private static readonly RaftReplicationOptions SlowTransfers = new() { SnapshotThresholdEntries = 5, SnapshotChunkBytes = 64 };

    [Fact]
    public async Task New_node_becomes_a_voter_under_steady_writes()
    {
        await using var load = await Load.StartAsync();
        var machine = new KeyValueStateMachine();

        var joiner = await load.StartNodeAsync(D, 4, machine);

        await load.WriteUntilAsync(() => load.Leader.Configuration.IsVoter(D), Limit, "the new node becomes a voter");
        await load.FinishAsync();
        await load.Kit.RunUntilAsync(() => joiner.AppliedIndex >= load.Leader.CommitIndex, Limit, "the new node applies every write");
        Contents(machine).Should().Equal(Contents(load.LeaderState));
    }

    [Fact]
    public async Task Voter_that_returns_too_far_behind_catches_up_under_steady_writes()
    {
        await using var load = await Load.StartAsync();
        var behind = load.Kit.Nodes.First(n => n != load.Leader);
        load.Kit.Hub.Partition([behind.Id], load.Kit.Nodes.Where(n => n != behind).Select(n => n.Id));
        await load.WriteUntilAsync(() => load.Leader.LogBaseIndex > behind.GetStatus().LastLogIndex, Limit, "the leader compacts past the voter's log");
        var missed = load.Leader.CommitIndex;

        load.Kit.Hub.HealPartitions();

        await load.WriteUntilAsync(() => behind.AppliedIndex >= missed, Limit, "the voter catches up");
        await load.FinishAsync();
        await load.Kit.RunUntilAsync(() => behind.AppliedIndex >= load.Leader.CommitIndex, Limit, "the voter applies every write");
        Contents(load.States[behind.Id]).Should().Equal(Contents(load.LeaderState));
    }

    [Fact]
    public async Task Leader_compacts_again_after_the_receiver_goes_silent_during_a_transfer()
    {
        await using var load = await Load.StartAsync();
        await load.StartNodeAsync(D, 4, new KeyValueStateMachine());
        await load.WriteUntilAsync(
            () => load.Leader.CommitIndex - load.Leader.LogBaseIndex > SlowTransfers.SnapshotThresholdEntries * 3,
            Limit,
            "the leader puts snapshots off while it sends one");
        load.Leader.Configuration.IsVoter(D).Should().BeFalse("the transfer is not over");
        var held = load.Leader.LogBaseIndex;

        load.Kit.Hub.Partition([D], load.Kit.Nodes.Where(n => n.Id != D).Select(n => n.Id));

        await load.WriteUntilAsync(() => load.Leader.LogBaseIndex > held, RaftTimingOptions.Default.SnapshotHoldTimeout + TimeSpan.FromSeconds(1), "the leader gives up waiting");
        load.Leader.Configuration.IsMember(D).Should().BeTrue("the silent node is not removed as stale yet");

        // The silent node does not put off the snapshots after that either.
        held = load.Leader.LogBaseIndex;
        await load.WriteUntilAsync(() => load.Leader.LogBaseIndex > held, TimeSpan.FromSeconds(1), "the leader takes snapshots at the usual rate again");
        await load.FinishAsync();
    }

    private static string[] Contents(KeyValueStateMachine machine) =>
        [.. machine.Items.Select(i => $"{i.Key}={Encoding.UTF8.GetString(i.Value.Span)}")];

    /// <summary>
    /// Three voters that hold <see cref="StateKeys"/> keys, on a network with a delay, and a
    /// client that overwrites one key per clock step without waiting for the results.
    /// </summary>
    private sealed class Load : IAsyncDisposable
    {
        private readonly List<Task> _writes = [];

        public NodeTestKit Kit { get; } = new();

        public Dictionary<NodeId, KeyValueStateMachine> States { get; } = [];

        public RaftNode Leader { get; private set; } = null!;

        public KeyValueStateMachine LeaderState => States[Leader.Id];

        public static async Task<Load> StartAsync()
        {
            var load = new Load();
            load.Kit.Hub.Faults = new FaultPolicy { MinDelay = TimeSpan.FromMilliseconds(10), MaxDelay = TimeSpan.FromMilliseconds(10) };
            foreach (var (id, seed) in new[] { (A, 1), (B, 2), (C, 3) })
            {
                await load.StartNodeAsync(id, seed, new KeyValueStateMachine());
            }

            await load.Kit.RunUntilAsync(() => load.Kit.Leaders.Count() == 1, Limit, "the nodes elect a leader");
            load.Leader = load.Kit.Leaders.Single();
            await load.WriteUntilAsync(() => load.LeaderState.Items.Count == StateKeys && load.Leader.LogBaseIndex > StateKeys, Limit, "the leader's snapshot holds every key");
            return load;
        }

        public Task<RaftNode> StartNodeAsync(NodeId id, int seed, KeyValueStateMachine machine)
        {
            States[id] = machine;
            return Kit.StartAsync(id, ThreeVoters, new InMemoryStorage(), seed, machine, b => b.WithReplication(SlowTransfers));
        }

        public async Task WriteUntilAsync(Func<bool> condition, TimeSpan limit, string because)
        {
            for (var elapsed = TimeSpan.Zero; !condition(); elapsed += Step)
            {
                elapsed.Should().BeLessThan(limit, because);
                var command = KeyValueStateMachine.SetCommand($"key-{_writes.Count % StateKeys}", Encoding.UTF8.GetBytes($"value-{_writes.Count:D10}"));
                _writes.Add(Leader.ProposeAsync(command, TestContext.Current.CancellationToken));
                Kit.Time.Advance(Step);
                await Kit.SettleAsync();
            }
        }

        /// <summary>
        /// Waits for every write: none may fail.
        /// </summary>
        public async Task FinishAsync()
        {
            var all = Task.WhenAll(_writes);
            await Kit.RunUntilAsync(() => all.IsCompleted, Limit, "every write completes");
            await all;
        }

        public ValueTask DisposeAsync() => Kit.DisposeAsync();
    }
}
