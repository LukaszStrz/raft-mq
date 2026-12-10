using System.Collections.Immutable;
using System.Text;
using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Snapshots on running nodes (T18): the applier takes them, the log is compacted, a node restarts
/// from one, and a follower too far behind catches up by one.
/// </summary>
public sealed class SnapshotTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly ClusterConfiguration OneVoter = new([A], [], []);
    private static readonly RaftReplicationOptions EveryFiveEntries = new() { SnapshotThresholdEntries = 5, SnapshotChunkBytes = 16 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Node_takes_a_snapshot_with_its_sessions_and_compacts_its_log()
    {
        await using var kit = new NodeTestKit();
        var storage = new KeptStorage();
        var node = await StartAsync(kit, A, OneVoter, storage);
        await kit.RunUntilAsync(() => node.IsLeader, Limit, "the single voter leads");

        for (var i = 0; i < 8; i++)
        {
            await ProposeAsync(kit, node, $"k{i}", "v");
        }

        await kit.RunUntilAsync(() => storage.Inner.LoadAsync(Ct).AsTask().Result.Snapshot is not null, Limit, "a snapshot is taken");
        var state = await storage.Inner.LoadAsync(Ct);
        state.Snapshot!.LastIncludedIndex.Should().BeGreaterThanOrEqualTo(5);
        state.FirstLogIndex.Should().Be(state.Snapshot.LastIncludedIndex + 1, "storage compacts its log behind the snapshot");
        await kit.RunUntilAsync(() => node.LogBaseIndex == state.Snapshot.LastIncludedIndex, Limit, "the node's log is compacted too");

        await using var data = (await storage.Inner.OpenSnapshotAsync(Ct))!;
        var sessions = SnapshotFormat.ReadHeader(data, RaftTimingOptions.Default.ClientSessionTimeout);
        sessions.Count.Should().Be(1, "the node's own client session is part of the snapshot");
        var restored = new KeyValueStateMachine();
        await restored.RestoreSnapshotAsync(data, Ct);
        restored.Items.Keys.Should().HaveCountGreaterThanOrEqualTo(4);
    }

    [Fact]
    public async Task Restarted_node_restores_its_state_from_the_snapshot_and_applies_the_rest_of_the_log()
    {
        var storage = new KeptStorage();
        await using (var kit = new NodeTestKit())
        {
            var node = await StartAsync(kit, A, OneVoter, storage);
            await kit.RunUntilAsync(() => node.IsLeader, Limit, "the single voter leads");
            for (var i = 0; i < 12; i++)
            {
                await ProposeAsync(kit, node, $"k{i}", $"v{i}");
            }

            await kit.RunUntilAsync(() => storage.Inner.LoadAsync(Ct).AsTask().Result.Snapshot is not null, Limit, "a snapshot is taken");
            await kit.StopAsync(node);
        }

        var state = await storage.Inner.LoadAsync(Ct);
        state.Snapshot.Should().NotBeNull();
        state.LastLogIndex.Should().BeGreaterThan(state.Snapshot!.LastIncludedIndex, "some entries are only in the log");

        await using (var kit = new NodeTestKit())
        {
            var machine = new KeyValueStateMachine();
            var node = await StartAsync(kit, A, OneVoter, storage, machine);
            machine.Items.Should().HaveCountGreaterThanOrEqualTo((int)state.Snapshot.LastIncludedIndex - 1, "the snapshot is restored on start");
            await kit.RunUntilAsync(() => node.IsLeader && node.AppliedIndex > state.LastLogIndex, Limit, "the node applies the rest of the log");

            machine.Items.Keys.Should().BeEquivalentTo(Enumerable.Range(0, 12).Select(i => $"k{i}"));
            machine.Items.Should().ContainKey("k11").WhoseValue.ToArray().Should().Equal(Encoding.UTF8.GetBytes("v11"));
        }
    }

    [Fact]
    public async Task Follower_far_behind_catches_up_by_snapshot()
    {
        await using var kit = new NodeTestKit();
        var machines = new Dictionary<NodeId, KeyValueStateMachine>();
        var storages = new Dictionary<NodeId, KeptStorage>();
        foreach (var (id, seed) in new[] { (A, 1), (B, 2), (C, 3) })
        {
            machines[id] = new KeyValueStateMachine();
            storages[id] = new KeptStorage();
            await StartAsync(kit, id, ThreeVoters, storages[id], machines[id], seed);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, Limit, "the nodes elect a leader");
        var leader = kit.Leaders.Single();
        var behind = kit.Nodes.First(n => n != leader);
        kit.Hub.Partition([behind.Id], kit.Nodes.Where(n => n != behind).Select(n => n.Id));

        for (var i = 0; i < 20; i++)
        {
            await ProposeAsync(kit, leader, $"k{i}", new string('x', 10));
        }

        await kit.RunUntilAsync(() => leader.LogBaseIndex > behind.GetStatus().LastLogIndex, Limit, "the leader compacts past the follower's log");
        kit.Hub.HealPartitions();

        await kit.RunUntilAsync(() => behind.AppliedIndex >= leader.CommitIndex, Limit, "the follower catches up");
        Contents(machines[behind.Id]).Should().Equal(Contents(machines[leader.Id]));
        behind.LogBaseIndex.Should().BeGreaterThan(0, "the follower installed the leader's snapshot");
        (await storages[behind.Id].Inner.LoadAsync(Ct)).Snapshot.Should().NotBeNull("the follower stored the snapshot");

        // Replication goes on after the snapshot.
        await ProposeAsync(kit, leader, "after", "snapshot");
        await kit.RunUntilAsync(() => machines[behind.Id].Items.ContainsKey("after"), Limit, "the follower applies entries after the snapshot");
    }

    [Fact]
    public async Task Follower_that_cannot_restore_the_leader_snapshot_stops()
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, seed) in new[] { (A, 1), (B, 2) })
        {
            await StartAsync(kit, id, ThreeVoters, new KeptStorage(), seed: seed);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, Limit, "the nodes elect a leader");
        var leader = kit.Leaders.Single();
        for (var i = 0; i < 12; i++)
        {
            await ProposeAsync(kit, leader, $"k{i}", "v");
        }

        await kit.RunUntilAsync(() => leader.LogBaseIndex > 0, Limit, "the leader compacts its log");
        var broken = await kit.StartAsync(C, ThreeVoters, new KeptStorage(), 3, new UnrestorableStateMachine(), b => b.WithReplication(EveryFiveEntries));

        await kit.RunUntilAsync(() => broken.Completion.IsCompleted, Limit, "the follower stops");
        broken.Completion.IsFaulted.Should().BeTrue();
        broken.Completion.Exception!.InnerException!.InnerException.Should().BeOfType<InvalidDataException>();
    }

    private static string[] Contents(KeyValueStateMachine machine) =>
        [.. machine.Items.Select(i => $"{i.Key}={Encoding.UTF8.GetString(i.Value.Span)}")];

    private static Task<RaftNode> StartAsync(NodeTestKit kit, NodeId id, ClusterConfiguration configuration, KeptStorage storage, KeyValueStateMachine? machine = null, int seed = 1) =>
        kit.StartAsync(id, configuration, storage, seed, machine ?? new KeyValueStateMachine(), b => b.WithReplication(EveryFiveEntries));

    private static async Task ProposeAsync(NodeTestKit kit, RaftNode node, string key, string value)
    {
        var proposal = node.ProposeAsync(KeyValueStateMachine.SetCommand(key, Encoding.UTF8.GetBytes(value)), Ct);
        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the proposal completes");
        await proposal;
    }

    private sealed class UnrestorableStateMachine : IStateMachine
    {
        public ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken) => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

        public ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken) =>
            throw new InvalidDataException("This state machine cannot restore snapshots.");
    }

    /// <summary>
    /// An <see cref="InMemoryStorage"/> that outlives the node using it, so a test can restart the
    /// node on the same state or look into it after the node stopped.
    /// </summary>
    private sealed class KeptStorage : IRaftStorage
    {
        public InMemoryStorage Inner { get; } = new();

        public bool IsDurable => true;

        public ValueTask<RaftStorageState> LoadAsync(CancellationToken cancellationToken = default) => Inner.LoadAsync(cancellationToken);

        public ValueTask SaveTermAndVoteAsync(long term, NodeId? votedFor, CancellationToken cancellationToken = default) => Inner.SaveTermAndVoteAsync(term, votedFor, cancellationToken);

        public ValueTask AppendAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default) => Inner.AppendAsync(entries, cancellationToken);

        public ValueTask TruncateFromAsync(long index, CancellationToken cancellationToken = default) => Inner.TruncateFromAsync(index, cancellationToken);

        public ValueTask<IReadOnlyList<LogEntry>> ReadAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default) => Inner.ReadAsync(fromIndex, maxCount, cancellationToken);

        public ValueTask SaveSnapshotAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken = default) => Inner.SaveSnapshotAsync(metadata, data, cancellationToken);

        public ValueTask<Stream?> OpenSnapshotAsync(CancellationToken cancellationToken = default) => Inner.OpenSnapshotAsync(cancellationToken);

        public ValueTask SaveConfigurationAsync(PersistedConfiguration configuration, CancellationToken cancellationToken = default) => Inner.SaveConfigurationAsync(configuration, cancellationToken);

        public ValueTask SaveBootstrapLockAsync(ImmutableSortedSet<NodeId> lockedSet, CancellationToken cancellationToken = default) => Inner.SaveBootstrapLockAsync(lockedSet, cancellationToken);

        public ValueTask WipeAsync(CancellationToken cancellationToken = default) => Inner.WipeAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
