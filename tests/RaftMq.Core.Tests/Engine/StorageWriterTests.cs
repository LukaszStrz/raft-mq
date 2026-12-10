using System.Collections.Immutable;
using RaftMq.Engine;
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
}
