using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// The engine's snapshot layout and the chunked reads a leader sends.
/// </summary>
public sealed class SnapshotStoreTests
{
    private static readonly SnapshotMetadata AtFive = new(5, 2, ThreeVoters);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Header_round_trips_the_sessions_and_leaves_the_application_snapshot()
    {
        var sessions = new ClientSessions(TimeSpan.FromHours(1));
        var entry = new LogEntry(1, 1, LogEntryKind.Command, T0, CommandPayload(1));
        var admission = sessions.Admit(entry);
        sessions.Record(admission.Id!.Value, new CachedOutcome(false, new byte[] { 42 }));

        using var data = new MemoryStream();
        SnapshotFormat.WriteHeader(data, sessions);
        data.Write([9, 8, 7]);
        data.Position = 0;
        var read = SnapshotFormat.ReadHeader(data, TimeSpan.FromHours(1));

        read.Count.Should().Be(1);
        read.ClusterTime.Should().Be(T0);
        read.Admit(entry).Verdict.Should().Be(AdmissionVerdict.Duplicate);
        var rest = new byte[8];
        data.Read(rest).Should().Be(3);
        rest[..3].Should().Equal(9, 8, 7);
    }

    [Fact]
    public void Data_without_the_header_is_rejected()
    {
        using var data = new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14]);

        var read = () => SnapshotFormat.ReadHeader(data, TimeSpan.FromHours(1));

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Chunks_never_exceed_the_chunk_size_and_the_last_one_is_marked_done()
    {
        await using var storage = new InMemoryStorage();
        var bytes = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        using var store = new SnapshotStore(storage, null);
        (await store.SaveAsync(AtFive, new MemoryStream(bytes), Ct)).Should().BeTrue();

        var received = new List<byte>();
        var offset = 0L;
        while (true)
        {
            var chunk = (await store.TryReadChunkAsync(AtFive, offset, 32, Ct))!.Value;
            chunk.Data.Length.Should().BeLessThanOrEqualTo(32);
            received.AddRange(chunk.Data.ToArray());
            offset += chunk.Data.Length;
            if (chunk.Done)
            {
                break;
            }
        }

        received.Should().Equal(bytes);
        offset.Should().Be(100);
    }

    [Fact]
    public async Task Chunk_of_a_snapshot_that_is_no_longer_stored_is_not_read()
    {
        await using var storage = new InMemoryStorage();
        using var store = new SnapshotStore(storage, null);
        await store.SaveAsync(AtFive, new MemoryStream([1, 2, 3]), Ct);
        var newer = new SnapshotMetadata(8, 2, ThreeVoters);
        await store.SaveAsync(newer, new MemoryStream([4, 5]), Ct);

        (await store.TryReadChunkAsync(AtFive, 0, 32, Ct)).Should().BeNull();
        (await store.TryReadChunkAsync(newer, 0, 32, Ct))!.Value.Data.ToArray().Should().Equal(4, 5);
    }

    [Fact]
    public async Task An_older_snapshot_than_the_stored_one_is_not_saved()
    {
        await using var storage = new InMemoryStorage();
        using var store = new SnapshotStore(storage, null);
        await store.SaveAsync(new SnapshotMetadata(8, 2, ThreeVoters), new MemoryStream([1]), Ct);

        (await store.SaveAsync(AtFive, new MemoryStream([2]), Ct)).Should().BeFalse();
        store.Current!.LastIncludedIndex.Should().Be(8);
    }
}
