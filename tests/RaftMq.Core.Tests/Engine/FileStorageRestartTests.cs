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
        var back = await kit.StartAsync(leader.Id, ThreeVoters, restarted, seed: seed * 100);

        await kit.RunUntilAsync(() => back.CommitIndex >= successor.CommitIndex, TimeSpan.FromSeconds(30), "the restarted node catches up");
        await AssertCommittedLogsMatchAsync(successor.CommitIndex);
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
            await AssertCommittedLogsMatchAsync(committed);
        }
    }

    private string Directory(NodeId id) => _root.Sub(id.ToString());

    private async Task StartAsync(NodeTestKit kit, NodeId id, int seed)
    {
        var storage = new FileStorage(Directory(id));
        _storages[id] = storage;
        await kit.StartAsync(id, ThreeVoters, storage, seed);
    }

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
            leader.Post(new Propose(LogEntryKind.Command, new byte[] { (byte)i, 0xAB })).Should().BeTrue();
        }

        await kit.RunUntilAsync(
            () => kit.Nodes.All(n => n.CommitIndex == target),
            TimeSpan.FromSeconds(10),
            "the proposals commit everywhere");
    }

    private long StoredLastIndex(NodeId id) => _storages[id].LoadAsync(Ct).AsTask().GetAwaiter().GetResult().LastLogIndex;

    private async Task AssertCommittedLogsMatchAsync(long commitIndex)
    {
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
