using System.Collections.Concurrent;
using System.Collections.Immutable;
using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

public sealed class StorageWriterTests
{
    [Fact]
    public async Task Writes_complete_in_order_with_term_and_vote_before_the_log()
    {
        var storage = new GatedStorage();
        var completed = new List<long>();
        await using (var writer = new StorageWriter(storage, (write, error) =>
        {
            error.Should().BeNull();
            lock (completed)
            {
                completed.Add(write.Sequence);
            }
        }))
        {
            storage.Block();
            writer.Enqueue(new StorageWrite(1, new TermAndVote(1, A), new LogWrite(null, [Entry(1, 1), Entry(2, 1)])));
            writer.Enqueue(new StorageWrite(2, null, new LogWrite(2, [Entry(2, 1)])));
            writer.Enqueue(new StorageWrite(3, new TermAndVote(2, null), null));
            await Task.Delay(20, TestContext.Current.CancellationToken);
            completed.Should().BeEmpty();

            storage.Release();
            await NodeTestKit.EventuallyAsync(() => { lock (completed) { return completed.Count == 3; } }, "all writes complete");
        }

        completed.Should().Equal(1, 2, 3);
        var state = await storage.LoadAsync(TestContext.Current.CancellationToken);
        (state.CurrentTerm, state.VotedFor, state.LastLogIndex).Should().Be((2L, (NodeId?)null, 2L));
    }

    [Fact]
    public async Task Writer_stops_at_the_first_failure()
    {
        var storage = new GatedStorage { FailWith = new IOException("disk gone") };
        var results = new List<(long, Exception?)>();
        await using (var writer = new StorageWriter(storage, (write, error) =>
        {
            lock (results)
            {
                results.Add((write.Sequence, error));
            }
        }))
        {
            writer.Enqueue(new StorageWrite(1, new TermAndVote(1, null), null));
            writer.Enqueue(new StorageWrite(2, new TermAndVote(2, null), null));
            await NodeTestKit.EventuallyAsync(() => { lock (results) { return results.Count > 0; } }, "the first write fails");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        results.Should().ContainSingle().Which.Should().Match<(long Sequence, Exception? Error)>(r => r.Sequence == 1 && r.Error is IOException);
        storage.CompletedWrites.Should().Be(0);
    }

    [Fact]
    public async Task Queued_appends_are_stored_together_and_keep_their_place_around_other_writes()
    {
        var run = await RunBlockedAsync(
            Append(2, Entry(1, 1)),
            Append(3, Entry(2, 1), Entry(3, 1)),
            Append(4, Entry(4, 1)),
            new StorageWrite(5, null, new LogWrite(4, [Entry(4, 2)])),
            Append(6, Entry(5, 2)),
            Append(7, Entry(6, 2)),
            new StorageWrite(8, new TermAndVote(3, null), new LogWrite(null, [Entry(7, 3)])),
            Append(9, Entry(8, 3)));

        run.Storage.Operations.Should().Equal(
            "term 1", "append 1-4", "truncate 4", "append 4-4", "append 5-6", "term 3", "append 7-7", "append 8-8");
        run.Completed.Should().Equal(1, 2, 3, 4, 5, 6, 7, 8, 9);
        var stored = await run.Storage.ReadAsync(1, 10, TestContext.Current.CancellationToken);
        stored.Select(e => (e.Index, e.Term)).Should().Equal((1, 1), (2, 1), (3, 1), (4, 2), (5, 2), (6, 2), (7, 3), (8, 3));
    }

    [Fact]
    public async Task Appends_are_joined_only_up_to_the_byte_limit()
    {
        // As base64, two of these fit under the limit and three do not.
        const int third = (int)(StorageWriter.MaxGroupBytes / 4);
        const int over = (int)StorageWriter.MaxGroupBytes;

        var run = await RunBlockedAsync(
            Append(2, Entry(1, 1, third)),
            Append(3, Entry(2, 1, third)),
            Append(4, Entry(3, 1, third)),
            Append(5, Entry(4, 1, over)),
            Append(6, Entry(5, 1)));

        run.Storage.Operations.Should().Equal("term 1", "append 1-2", "append 3-3", "append 4-4", "append 5-5");
        run.Completed.Should().Equal(1, 2, 3, 4, 5, 6);
    }

    [Fact]
    public async Task Joined_appends_complete_only_once_they_are_stored()
    {
        var storage = new GatedStorage();
        var completed = new ConcurrentQueue<long>();
        await using var writer = new StorageWriter(storage, (write, _) => completed.Enqueue(write.Sequence));
        await EnqueueBehindABlockedWriteAsync(storage, writer, Append(2, Entry(1, 1)), Append(3, Entry(2, 1)));

        storage.ReleaseOne();
        await NodeTestKit.EventuallyAsync(() => completed.Count == 1 && storage.WaitingWrites == 1, "the joined append reaches the storage");
        await Task.Delay(20, TestContext.Current.CancellationToken);
        completed.Should().Equal(1);

        storage.Release();
        await NodeTestKit.EventuallyAsync(() => completed.Count == 3, "the joined appends complete");
        completed.Should().Equal(1, 2, 3);
        storage.Operations.Should().Equal("term 1", "append 1-2");
    }

    [Fact]
    public async Task Failed_joined_append_reports_no_write_as_stored()
    {
        var storage = new GatedStorage();
        var results = new ConcurrentQueue<(long Sequence, Exception? Error)>();
        await using (var writer = new StorageWriter(storage, (write, error) => results.Enqueue((write.Sequence, error))))
        {
            await EnqueueBehindABlockedWriteAsync(storage, writer, Append(2, Entry(1, 1)), Append(3, Entry(2, 1)), Append(4, Entry(3, 1)));
            storage.ReleaseOne();
            await NodeTestKit.EventuallyAsync(() => results.Count == 1 && storage.WaitingWrites == 1, "the joined append reaches the storage");
            storage.FailWith = new IOException("disk gone");
            storage.Release();
            await NodeTestKit.EventuallyAsync(() => results.Count > 1, "the joined append fails");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        results.Should().HaveCount(2);
        results.First().Should().Be((1L, (Exception?)null));
        results.Last().Sequence.Should().Be(2);
        results.Last().Error.Should().BeOfType<IOException>();
        storage.Operations.Should().Equal("term 1");
    }

    [Fact]
    public async Task Dispose_cancels_a_blocked_write()
    {
        var storage = new GatedStorage();
        var calls = 0;
        var writer = new StorageWriter(storage, (_, _) => Interlocked.Increment(ref calls));
        storage.Block();
        writer.Enqueue(new StorageWrite(1, new TermAndVote(1, null), new LogWrite(null, ImmutableArray<LogEntry>.Empty)));

        await writer.DisposeAsync();

        calls.Should().Be(0);
        storage.CompletedWrites.Should().Be(0);
    }

    private static StorageWrite Append(long sequence, params ImmutableArray<LogEntry> entries) =>
        new(sequence, null, new LogWrite(null, entries));

    /// <summary>
    /// Queues <paramref name="writes"/> while write 1, which stores term 1, is held back.
    /// </summary>
    private static async Task EnqueueBehindABlockedWriteAsync(GatedStorage storage, StorageWriter writer, params StorageWrite[] writes)
    {
        storage.Block();
        writer.Enqueue(new StorageWrite(1, new TermAndVote(1, null), null));
        await NodeTestKit.EventuallyAsync(() => storage.WaitingWrites == 1, "the first write reaches the storage");
        foreach (var write in writes)
        {
            writer.Enqueue(write);
        }
    }

    /// <summary>
    /// Queues <paramref name="writes"/> behind a write held back by the storage, then lets all through.
    /// </summary>
    private static async Task<(GatedStorage Storage, long[] Completed)> RunBlockedAsync(params StorageWrite[] writes)
    {
        var storage = new GatedStorage(keptOnDispose: true);
        var completed = new ConcurrentQueue<long>();
        await using var writer = new StorageWriter(storage, (write, error) =>
        {
            error.Should().BeNull();
            completed.Enqueue(write.Sequence);
        });
        await EnqueueBehindABlockedWriteAsync(storage, writer, writes);
        storage.Release();
        await NodeTestKit.EventuallyAsync(() => completed.Count == writes.Length + 1, "all writes complete");
        return (storage, [.. completed]);
    }
}
