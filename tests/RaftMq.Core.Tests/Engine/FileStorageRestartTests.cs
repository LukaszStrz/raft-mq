using RaftMq.Engine;
using RaftMq.Storage;
using RaftMq.Tests.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Nodes on <see cref="FileStorage"/> in temp directories crash and restart under the same id, and
/// come back with their term, vote and log.
/// </summary>
public sealed class FileStorageRestartTests : IDisposable
{
    private static readonly NodeId[] Ids = [A, B, C];

    private readonly TempDirectory _root = new();
    private readonly Dictionary<NodeId, FileStorage> _storages = [];
    private int _writesInFlight;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _root.Dispose();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Crashed_leader_restarts_with_its_state_and_catches_up(int seed)
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in Ids.Select((id, i) => (id, i)))
        {
            await StartAsync(kit, id, (seed * 10) + i);
        }

        var leader = await ElectAsync(kit);
        await ProposeAndCommitAsync(kit, leader, count: 5);
        var committed = leader.CommitIndex;
        var crashedTerm = leader.Term;
        await kit.StopAsync(leader);

        var successor = await ElectAsync(kit);
        successor.Id.Should().NotBe(leader.Id);
        await ProposeAndCommitAsync(kit, successor, count: 3);

        var restarted = new FileStorage(Directory(leader.Id));
        var recovered = await restarted.LoadAsync(Ct);
        recovered.CurrentTerm.Should().BeGreaterThanOrEqualTo(crashedTerm, "the term survives the crash");
        recovered.LastLogIndex.Should().BeGreaterThanOrEqualTo(committed, "entries the node stored survive the crash");
        _storages[leader.Id] = restarted;
        var back = await kit.StartAsync(leader.Id, ThreeVoters, Track(restarted), seed: seed * 100);

        await kit.RunUntilAsync(() => back.CommitIndex >= successor.CommitIndex, TimeSpan.FromSeconds(30), "the restarted node catches up");
        await AssertCommittedLogsMatchAsync(kit, successor.CommitIndex);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Whole_cluster_restarts_and_keeps_committed_entries(int seed)
    {
        long committed;
        long term;
        await using (var kit = new NodeTestKit())
        {
            foreach (var (id, i) in Ids.Select((id, i) => (id, i)))
            {
                await StartAsync(kit, id, (seed * 10) + i);
            }

            var leader = await ElectAsync(kit);
            await ProposeAndCommitAsync(kit, leader, count: 10);
            committed = leader.CommitIndex;
            term = leader.Term;
        }

        await using (var kit = new NodeTestKit())
        {
            foreach (var (id, i) in Ids.Select((id, i) => (id, i)))
            {
                await StartAsync(kit, id, (seed * 10) + i + 5);
                (await _storages[id].LoadAsync(Ct)).CurrentTerm.Should().BeGreaterThanOrEqualTo(term);
            }

            var leader = await ElectAsync(kit);
            leader.Term.Should().BeGreaterThan(term, "every node remembers the old term, so the new leader needs a later one");
            await ProposeAndCommitAsync(kit, leader, count: 1);
            leader.CommitIndex.Should().BeGreaterThan(committed);
            await AssertCommittedLogsMatchAsync(kit, committed);
        }
    }

    [Fact]
    public async Task Nodes_with_a_stored_configuration_skip_the_bootstrap_on_restart()
    {
        string incarnation;
        await using (var kit = new NodeTestKit())
        {
            foreach (var (id, i) in Ids.Select((id, i) => (id, i)))
            {
                await StartAsync(kit, id, i + 1, bootstrap: true);
            }

            var leader = await ElectAsync(kit);
            await ProposeAndCommitAsync(kit, leader, count: 2);
            incarnation = (await _storages[A].LoadAsync(Ct)).Configuration!.Incarnation;
        }

        await using (var kit = new NodeTestKit())
        {
            // Only one node restarts: it cannot form a cluster by itself, but it resumes as a voter.
            await StartAsync(kit, A, 7, bootstrap: true);
            var node = kit.Nodes.Single();

            node.IsBootstrapping.Should().BeFalse("its storage holds a configuration");
            node.Configuration.Should().Be(ThreeVoters);
            await kit.RunForAsync(TimeSpan.FromSeconds(3));
            node.Role.Should().BeOneOf(RaftRole.PreCandidate, RaftRole.Follower);
            (await _storages[A].LoadAsync(Ct)).Configuration!.Incarnation.Should().Be(incarnation);
        }
    }

    /// <summary>
    /// Counts the writes in progress, so that the kit settles only once the disk caught up.
    /// </summary>
    private sealed class TrackedStorage(FileStorage inner, Action<int> inFlight) : IRaftStorage
    {
        public bool IsDurable => inner.IsDurable;

        public ValueTask<RaftStorageState> LoadAsync(CancellationToken cancellationToken = default) => inner.LoadAsync(cancellationToken);

        public ValueTask SaveTermAndVoteAsync(long term, NodeId? votedFor, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.SaveTermAndVoteAsync(term, votedFor, cancellationToken));

        public ValueTask AppendAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.AppendAsync(entries, cancellationToken));

        public ValueTask TruncateFromAsync(long index, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.TruncateFromAsync(index, cancellationToken));

        public ValueTask<IReadOnlyList<LogEntry>> ReadAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(fromIndex, maxCount, cancellationToken);

        public ValueTask SaveSnapshotAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.SaveSnapshotAsync(metadata, data, cancellationToken));

        public ValueTask<Stream?> OpenSnapshotAsync(CancellationToken cancellationToken = default) => inner.OpenSnapshotAsync(cancellationToken);

        public ValueTask SaveConfigurationAsync(PersistedConfiguration configuration, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.SaveConfigurationAsync(configuration, cancellationToken));

        public ValueTask SaveBootstrapLockAsync(System.Collections.Immutable.ImmutableSortedSet<NodeId> lockedSet, CancellationToken cancellationToken = default) =>
            TrackAsync(() => inner.SaveBootstrapLockAsync(lockedSet, cancellationToken));

        public ValueTask WipeAsync(CancellationToken cancellationToken = default) => TrackAsync(() => inner.WipeAsync(cancellationToken));

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private async ValueTask TrackAsync(Func<ValueTask> write)
        {
            inFlight(1);
            try
            {
                await write();
            }
            finally
            {
                inFlight(-1);
            }
        }
    }

    private string Directory(NodeId id) => _root.Sub(id.ToString());

    private async Task StartAsync(NodeTestKit kit, NodeId id, int seed, bool bootstrap = false)
    {
        var storage = new FileStorage(Directory(id));
        _storages[id] = storage;
        if (kit.IdleChecks.Count == 0)
        {
            // Real disk writes take real time while the test moves a fake clock: wait for them, or
            // a slow fsync looks like a dead leader.
            kit.IdleChecks.Add(() => Volatile.Read(ref _writesInFlight) == 0);
        }

        await kit.StartAsync(id, bootstrap ? null : ThreeVoters, Track(storage), seed);
    }

    private TrackedStorage Track(FileStorage storage) => new(storage, delta => Interlocked.Add(ref _writesInFlight, delta));

    /// <summary>
    /// Runs until one leader is elected and every node has committed everything the leader stored,
    /// its no-op included.
    /// </summary>
    private async Task<RaftNode> ElectAsync(NodeTestKit kit)
    {
        await kit.RunUntilAsync(
            () => kit.Leaders.Count() == 1 && kit.Nodes.All(n => n.LeaderId == kit.Leaders.Single().Id),
            TimeSpan.FromSeconds(30),
            "the nodes elect a leader");
        var leader = kit.Leaders.Single();
        await kit.RunUntilAsync(
            () => leader.CommitIndex == StoredLastIndex(leader.Id) && kit.Nodes.All(n => n.CommitIndex == leader.CommitIndex),
            TimeSpan.FromSeconds(10),
            "the leader's no-op commits everywhere");
        return leader;
    }

    private static async Task ProposeAndCommitAsync(NodeTestKit kit, RaftNode leader, int count)
    {
        var target = leader.CommitIndex + count;
        for (var i = 0; i < count; i++)
        {
            leader.Post(new Propose(LogEntryKind.Command, CommandPayload((byte)i, 0xAB))).Should().BeTrue();
        }

        await kit.RunUntilAsync(
            () => kit.Nodes.All(n => n.CommitIndex == target),
            TimeSpan.FromSeconds(10),
            "the proposals commit everywhere");
    }

    private long StoredLastIndex(NodeId id) => _storages[id].LoadAsync(Ct).AsTask().GetAwaiter().GetResult().LastLogIndex;

    /// <summary>
    /// Checks that every node stored the same entries up to <paramref name="commitIndex"/>. A
    /// follower learns the commit index before its own write of the entries completes, so this first
    /// runs until every node stored them.
    /// </summary>
    private async Task AssertCommittedLogsMatchAsync(NodeTestKit kit, long commitIndex)
    {
        await kit.RunUntilAsync(
            () => Ids.All(id => StoredLastIndex(id) >= commitIndex),
            TimeSpan.FromSeconds(10),
            "every node stores the committed entries");
        var logs = new List<string>();
        foreach (var storage in Ids.Select(id => _storages[id]))
        {
            var entries = await storage.ReadAsync(1, (int)commitIndex, Ct);
            entries.Should().HaveCount((int)commitIndex);
            logs.Add(string.Join(",", entries.Select(e => $"{e.Index}/{e.Term}/{e.Kind}/{Convert.ToHexString(e.Payload.Span)}")));
        }

        logs.Should().AllBe(logs[0], "committed entries are the same on every node");
    }
}
