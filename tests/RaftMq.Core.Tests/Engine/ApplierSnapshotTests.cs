using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// When the applier takes a snapshot that is due while the node sends its last one to a follower.
/// </summary>
public sealed class ApplierSnapshotTests
{
    private const int ThresholdEntries = 2;
    private const int ThresholdBytes = 1_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Held_snapshot_is_taken_with_the_first_entry_after_the_hold_ends()
    {
        // The applier asks from the second entry on, when a snapshot is due.
        var asked = 0;

        var first = await FirstSnapshotAsync(lastSnapshotBytes: 0, entryBytes: 100, held: () => ++asked <= 3);

        first.Should().Be(ThresholdEntries + 3);
    }

    [Theory]
    [InlineData(0, 400, 3)] // 3 * 400 + 192 >= 1,000
    [InlineData(2_000, 400, 6)] // 6 * 400 + 4 * 192 >= 1,000 + 2,000
    [InlineData(0, ProposalHeader.Size, 7)] // 7 * 32 + 5 * 192 >= 1,000: tiny entries count too
    public async Task Held_snapshot_is_taken_once_the_log_grew_by_the_byte_threshold_and_the_last_snapshots_size(int lastSnapshotBytes, int entryBytes, long expected)
    {
        var first = await FirstSnapshotAsync(lastSnapshotBytes, entryBytes, held: () => true);

        first.Should().Be(expected);
    }

    /// <summary>
    /// Applies 30 entries of <paramref name="entryBytes"/> bytes each, on a node whose last snapshot had
    /// <paramref name="lastSnapshotBytes"/> bytes, and returns the index of the first snapshot.
    /// </summary>
    private static async Task<long> FirstSnapshotAsync(long lastSnapshotBytes, int entryBytes, Func<bool> held)
    {
        var entries = Enumerable.Range(1, 30)
            .Select(i => new LogEntry(i, 1, LogEntryKind.Command, T0, CommandPayload(new byte[entryBytes - ProposalHeader.Size])))
            .ToArray();
        await using var storage = new InMemoryStorage();
        await storage.AppendAsync(entries, Ct);
        using var store = new SnapshotStore(storage, null, lastSnapshotBytes);
        var first = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new SnapshotPolicy(
            store,
            ThresholdEntries,
            ThresholdBytes,
            TimeSpan.FromHours(1),
            ThreeVoters,
            DurableLogIndex: () => long.MaxValue,
            Held: held,
            Stored: snapshot => first.TrySetResult(snapshot.LastIncludedIndex));
        await using var applier = new Applier(new CountingStateMachine(), 0, new ClientSessions(TimeSpan.FromHours(1)), NullLogger.Instance, policy);

        foreach (var entry in entries)
        {
            applier.Enqueue(entry);
        }

        return await first.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }
}
