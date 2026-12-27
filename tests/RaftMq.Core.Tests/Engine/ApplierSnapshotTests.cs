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
    private const int EntryBytes = 100;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Held_snapshot_is_taken_with_the_first_entry_after_the_hold_ends()
    {
        // The applier asks from the second entry on, when a snapshot is due.
        var asked = 0;

        var first = await FirstSnapshotAsync(lastSnapshotBytes: 0, held: () => ++asked <= 3);

        first.Should().Be(ThresholdEntries + 3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task Held_snapshot_is_taken_once_the_log_grew_by_the_byte_threshold_and_the_last_snapshots_size(int lastSnapshotBytes)
    {
        var first = await FirstSnapshotAsync(lastSnapshotBytes, held: () => true);

        first.Should().Be((ThresholdBytes + lastSnapshotBytes) / EntryBytes);
    }

    /// <summary>
    /// Applies 30 entries of <see cref="EntryBytes"/> bytes each, on a node whose last snapshot had
    /// <paramref name="lastSnapshotBytes"/> bytes, and returns the index of the first snapshot.
    /// </summary>
    private static async Task<long> FirstSnapshotAsync(long lastSnapshotBytes, Func<bool> held)
    {
        var entries = Enumerable.Range(1, 30)
            .Select(i => new LogEntry(i, 1, LogEntryKind.Command, T0, CommandPayload(new byte[EntryBytes - ProposalHeader.Size])))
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
