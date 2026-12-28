using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// A leader whose disk is slower than its followers' (issue #153): commits go on without it, so its
/// unsaved entries must not pile up.
/// </summary>
public sealed class SlowLeaderDiskTests
{
    private const int WritesPerRound = 16;
    private const int Rounds = 50;

    [Fact]
    public async Task Unsaved_entries_do_not_grow_while_each_disk_write_takes_as_long_as_many_proposals()
    {
        await using var kit = new NodeTestKit();
        var storages = new Dictionary<NodeId, GatedStorage>();
        foreach (var (id, seed) in new[] { (A, 1), (B, 2), (C, 3) })
        {
            await kit.StartAsync(id, ThreeVoters, storages[id] = new GatedStorage(), seed);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "the nodes elect a leader");
        var leader = kit.Leaders.Single();
        var disk = storages[leader.Id];
        await kit.SettleAsync();
        disk.Block();

        // In each round the leader's disk finishes one write while 16 proposals arrive.
        var writes = new List<Task>();
        for (var round = 0; round < Rounds; round++)
        {
            for (var i = 0; i < WritesPerRound; i++)
            {
                writes.Add(leader.ProposeAsync(KeyValueStateMachine.SetCommand($"key-{i}", new byte[100]), TestContext.Current.CancellationToken));
            }

            // Every proposal commits without the leader's disk, so it is in the leader's log and queued.
            await NodeTestKit.EventuallyAsync(() => writes.TrueForAll(w => w.IsCompletedSuccessfully), "the followers commit the round's writes");
            await NodeTestKit.EventuallyAsync(() => disk.WaitingWrites == 1, "the leader's disk is busy");
            var completed = disk.CompletedWrites;
            disk.ReleaseOne();
            await NodeTestKit.EventuallyAsync(() => disk.CompletedWrites > completed, "the leader's disk finishes a write");

            var stored = (await disk.LoadAsync(TestContext.Current.CancellationToken)).LastLogIndex;
            (leader.LastLogIndex - stored).Should().BeLessThanOrEqualTo(2 * WritesPerRound, $"round {round} should not add to a backlog");
        }

        disk.Release();
    }
}
