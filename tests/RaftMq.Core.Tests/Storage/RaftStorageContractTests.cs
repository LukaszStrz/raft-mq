using System.Collections.Concurrent;
using System.Collections.Immutable;
using RaftMq.Storage;

namespace RaftMq.Tests.Storage;

/// <summary>
/// The contract tests every <see cref="IRaftStorage"/> must pass (see the remarks on
/// <see cref="IRaftStorage"/>). A storage's test class derives from this one and implements
/// <see cref="CreateStorageAsync"/>; a durable storage also overrides <see cref="ReopenAsync"/>.
/// </summary>
/// <remarks>
/// xUnit creates one instance per test, so each test gets fresh storage. Storages created here are
/// disposed after each test.
/// </remarks>
public abstract class RaftStorageContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly ConcurrentBag<IRaftStorage> _storages = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates a new, empty storage.
    /// </summary>
    /// <returns>The storage.</returns>
    protected abstract ValueTask<IRaftStorage> CreateStorageAsync();

    /// <summary>
    /// Disposes a durable storage and opens a new instance over the same data, as a restarted process
    /// would. The default returns <see langword="null"/>, which skips the durability tests.
    /// </summary>
    /// <param name="storage">The storage to close.</param>
    /// <returns>The reopened storage, or <see langword="null"/> if the storage is not durable.</returns>
    protected virtual ValueTask<IRaftStorage?> ReopenAsync(IRaftStorage storage) => ValueTask.FromResult<IRaftStorage?>(null);

    /// <inheritdoc />
    public virtual ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <inheritdoc />
    public virtual async ValueTask DisposeAsync()
    {
        foreach (var storage in _storages)
        {
            await storage.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task New_storage_is_empty()
    {
        var storage = await NewAsync();

        var state = await storage.LoadAsync(Ct);

        state.CurrentTerm.Should().Be(0);
        state.VotedFor.Should().BeNull();
        state.FirstLogIndex.Should().Be(1);
        state.LastLogIndex.Should().Be(0);
        state.LastLogTerm.Should().Be(0);
        state.Snapshot.Should().BeNull();
        state.Configuration.Should().BeNull();
        state.BootstrapLock.Should().BeNull();
        (await storage.ReadAsync(1, 10, Ct)).Should().BeEmpty();
        (await storage.OpenSnapshotAsync(Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Stores_term_and_vote()
    {
        var storage = await NewAsync();
        var candidate = NodeId.New();

        await storage.SaveTermAndVoteAsync(3, null, Ct);
        await storage.SaveTermAndVoteAsync(3, candidate, Ct);
        await storage.SaveTermAndVoteAsync(3, candidate, Ct);

        var state = await storage.LoadAsync(Ct);
        state.CurrentTerm.Should().Be(3);
        state.VotedFor.Should().Be(candidate);

        await storage.SaveTermAndVoteAsync(4, null, Ct);

        state = await storage.LoadAsync(Ct);
        state.CurrentTerm.Should().Be(4);
        state.VotedFor.Should().BeNull();
    }

    [Fact]
    public async Task Rejects_a_lower_term_without_changing_anything()
    {
        var storage = await NewAsync();
        var candidate = NodeId.New();
        await storage.SaveTermAndVoteAsync(5, candidate, Ct);

        var lower = async () => await storage.SaveTermAndVoteAsync(4, null, Ct);
        var negative = async () => await storage.SaveTermAndVoteAsync(-1, null, Ct);

        await lower.Should().ThrowAsync<InvalidOperationException>();
        await negative.Should().ThrowAsync<ArgumentOutOfRangeException>();
        var state = await storage.LoadAsync(Ct);
        state.CurrentTerm.Should().Be(5);
        state.VotedFor.Should().Be(candidate);
    }

    [Fact]
    public async Task Rejects_changing_or_clearing_a_vote_in_the_same_term()
    {
        var storage = await NewAsync();
        var first = NodeId.New();
        await storage.SaveTermAndVoteAsync(2, first, Ct);

        var change = async () => await storage.SaveTermAndVoteAsync(2, NodeId.New(), Ct);
        var clear = async () => await storage.SaveTermAndVoteAsync(2, null, Ct);
        var zero = async () => await storage.SaveTermAndVoteAsync(3, default(NodeId), Ct);

        await change.Should().ThrowAsync<InvalidOperationException>();
        await clear.Should().ThrowAsync<InvalidOperationException>();
        await zero.Should().ThrowAsync<ArgumentException>();
        var state = await storage.LoadAsync(Ct);
        state.CurrentTerm.Should().Be(2);
        state.VotedFor.Should().Be(first);
    }

    [Fact]
    public async Task Appends_and_reads_entries()
    {
        var storage = await NewAsync();
        var entries = Entries(1, 1, 1, 2, 2);

        await storage.AppendAsync(entries[..2], Ct);
        await storage.AppendAsync(entries[2..], Ct);
        await storage.AppendAsync([], Ct);

        var state = await storage.LoadAsync(Ct);
        state.FirstLogIndex.Should().Be(1);
        state.LastLogIndex.Should().Be(5);
        state.LastLogTerm.Should().Be(2);
        ShouldMatch(await storage.ReadAsync(1, 100, Ct), entries);
        ShouldMatch(await storage.ReadAsync(2, 2, Ct), entries[1..3]);
        ShouldMatch(await storage.ReadAsync(5, 1, Ct), entries[4..]);
        (await storage.ReadAsync(6, 1, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Copies_entry_payloads()
    {
        var storage = await NewAsync();
        byte[] payload = [1, 2, 3];
        await storage.AppendAsync([new LogEntry(1, 1, LogEntryKind.Command, Now, payload)], Ct);

        payload[0] = 99;

        (await storage.ReadAsync(1, 1, Ct))[0].Payload.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Rejects_entries_that_do_not_continue_the_log()
    {
        var storage = await NewAsync();
        await storage.AppendAsync(Entries(1, 1), Ct);

        var overlap = async () => await storage.AppendAsync([Entry(2, 1)], Ct);
        var gap = async () => await storage.AppendAsync([Entry(4, 1)], Ct);
        var gapInBatch = async () => await storage.AppendAsync([Entry(3, 1), Entry(5, 1)], Ct);

        await overlap.Should().ThrowAsync<ArgumentException>();
        await gap.Should().ThrowAsync<ArgumentException>();
        await gapInBatch.Should().ThrowAsync<ArgumentException>();
        (await storage.LoadAsync(Ct)).LastLogIndex.Should().Be(2);
    }

    [Fact]
    public async Task Rejects_entries_whose_term_goes_down()
    {
        var storage = await NewAsync();
        await storage.AppendAsync(Entries(1, 3), Ct);

        var lowerThanLast = async () => await storage.AppendAsync([Entry(3, 2)], Ct);
        var downInBatch = async () => await storage.AppendAsync([Entry(3, 4), Entry(4, 3)], Ct);
        var nullEntry = async () => await storage.AppendAsync([Entry(3, 3), null!], Ct);

        await lowerThanLast.Should().ThrowAsync<ArgumentException>();
        await downInBatch.Should().ThrowAsync<ArgumentException>();
        await nullEntry.Should().ThrowAsync<ArgumentNullException>();
        var state = await storage.LoadAsync(Ct);
        state.LastLogIndex.Should().Be(2);
        state.LastLogTerm.Should().Be(3);
    }

    [Fact]
    public async Task Truncates_from_an_index()
    {
        var storage = await NewAsync();
        var entries = Entries(1, 1, 2, 2, 3);
        await storage.AppendAsync(entries, Ct);

        await storage.TruncateFromAsync(4, Ct);

        var state = await storage.LoadAsync(Ct);
        state.LastLogIndex.Should().Be(3);
        state.LastLogTerm.Should().Be(2);
        ShouldMatch(await storage.ReadAsync(1, 10, Ct), entries[..3]);

        // Past the end is a no-op, and the log continues after the cut.
        await storage.TruncateFromAsync(10, Ct);
        await storage.AppendAsync([Entry(4, 5)], Ct);
        (await storage.LoadAsync(Ct)).LastLogTerm.Should().Be(5);

        await storage.TruncateFromAsync(1, Ct);
        state = await storage.LoadAsync(Ct);
        state.LastLogIndex.Should().Be(0);
        state.LastLogTerm.Should().Be(0);
    }

    [Fact]
    public async Task Rejects_truncating_before_the_log()
    {
        var storage = await NewAsync();
        await storage.AppendAsync(Entries(1, 1, 1), Ct);
        await SaveSnapshotAsync(storage, Snapshot(2, 1), [1]);

        var intoSnapshot = async () => await storage.TruncateFromAsync(2, Ct);
        var zero = async () => await storage.TruncateFromAsync(0, Ct);

        await intoSnapshot.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await zero.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await storage.LoadAsync(Ct)).LastLogIndex.Should().Be(3);
    }

    [Fact]
    public async Task Rejects_reads_outside_the_log()
    {
        var storage = await NewAsync();
        await storage.AppendAsync(Entries(1, 1, 1), Ct);
        await SaveSnapshotAsync(storage, Snapshot(1, 1), [1]);

        var compacted = async () => await storage.ReadAsync(1, 1, Ct);
        var pastEnd = async () => await storage.ReadAsync(5, 1, Ct);
        var noCount = async () => await storage.ReadAsync(2, 0, Ct);

        await compacted.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await pastEnd.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await noCount.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Snapshot_keeps_the_entries_after_a_matching_entry()
    {
        var storage = await NewAsync();
        var entries = Entries(1, 1, 2, 2, 3);
        await storage.AppendAsync(entries, Ct);
        var metadata = Snapshot(3, 2);

        await SaveSnapshotAsync(storage, metadata, [7, 8, 9]);

        var state = await storage.LoadAsync(Ct);
        state.Snapshot.Should().Be(metadata);
        state.FirstLogIndex.Should().Be(4);
        state.LastLogIndex.Should().Be(5);
        state.LastLogTerm.Should().Be(3);
        ShouldMatch(await storage.ReadAsync(4, 10, Ct), entries[3..]);
        (await ReadSnapshotAsync(storage)).Should().Equal(7, 8, 9);
    }

    [Fact]
    public async Task Snapshot_discards_a_log_that_does_not_match_it()
    {
        var storage = await NewAsync();
        await storage.AppendAsync(Entries(1, 1, 1), Ct);

        // A leader's snapshot that ends at index 2 in term 4: entry 2 here has another term.
        await SaveSnapshotAsync(storage, Snapshot(2, 4), [1]);

        var state = await storage.LoadAsync(Ct);
        state.FirstLogIndex.Should().Be(3);
        state.LastLogIndex.Should().Be(2);
        state.LastLogTerm.Should().Be(4);
        (await storage.ReadAsync(3, 10, Ct)).Should().BeEmpty();

        // A snapshot past the end of the log also leaves it empty, and appends continue after it.
        await SaveSnapshotAsync(storage, Snapshot(10, 5), [2]);
        await storage.AppendAsync([Entry(11, 5)], Ct);

        state = await storage.LoadAsync(Ct);
        state.FirstLogIndex.Should().Be(11);
        state.LastLogIndex.Should().Be(11);
        ShouldMatch(await storage.ReadAsync(11, 10, Ct), [Entry(11, 5)]);
        var wrongStart = async () => await storage.AppendAsync([Entry(13, 5)], Ct);
        await wrongStart.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Replaces_the_snapshot_and_keeps_open_streams_unchanged()
    {
        var storage = await NewAsync();
        await SaveSnapshotAsync(storage, Snapshot(2, 1), [1, 1]);
        await using var old = (await storage.OpenSnapshotAsync(Ct))!;

        await SaveSnapshotAsync(storage, Snapshot(2, 1), [2, 2, 2]);
        await SaveSnapshotAsync(storage, Snapshot(5, 2), [3]);

        using var oldBytes = new MemoryStream();
        await old.CopyToAsync(oldBytes, Ct);
        oldBytes.ToArray().Should().Equal(1, 1);
        (await ReadSnapshotAsync(storage)).Should().Equal(3);
        (await ReadSnapshotAsync(storage)).Should().Equal(3);
        (await storage.LoadAsync(Ct)).Snapshot.Should().Be(Snapshot(5, 2));
    }

    [Fact]
    public async Task Replacing_a_snapshot_at_the_same_index_keeps_the_log_after_it()
    {
        var storage = await NewAsync();
        var entries = Entries(1, 1, 2, 2, 3);
        await storage.AppendAsync(entries, Ct);
        await SaveSnapshotAsync(storage, Snapshot(3, 2), [1]);

        await SaveSnapshotAsync(storage, Snapshot(3, 2), [2]);

        var state = await storage.LoadAsync(Ct);
        state.FirstLogIndex.Should().Be(4);
        state.LastLogIndex.Should().Be(5);
        ShouldMatch(await storage.ReadAsync(4, 10, Ct), entries[3..]);
        (await ReadSnapshotAsync(storage)).Should().Equal(2);

        var otherTerm = async () => await SaveSnapshotAsync(storage, Snapshot(3, 1), [3]);
        await otherTerm.Should().ThrowAsync<ArgumentException>();
        (await storage.LoadAsync(Ct)).Should().Be(state);
        (await ReadSnapshotAsync(storage)).Should().Equal(2);
    }

    [Fact]
    public async Task Rejects_an_older_snapshot()
    {
        var storage = await NewAsync();
        await SaveSnapshotAsync(storage, Snapshot(5, 2), [1]);

        var older = async () => await SaveSnapshotAsync(storage, Snapshot(4, 2), [2]);

        await older.Should().ThrowAsync<ArgumentException>();
        (await storage.LoadAsync(Ct)).Snapshot.Should().Be(Snapshot(5, 2));
        (await ReadSnapshotAsync(storage)).Should().Equal(1);
    }

    [Fact]
    public async Task Reads_snapshot_data_from_the_current_position()
    {
        var storage = await NewAsync();
        using var data = new MemoryStream([9, 9, 1, 2]);
        data.Position = 2;

        await storage.SaveSnapshotAsync(Snapshot(1, 1), data, Ct);

        (await ReadSnapshotAsync(storage)).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Cancelled_snapshot_leaves_the_previous_one()
    {
        var storage = await NewAsync();
        await SaveSnapshotAsync(storage, Snapshot(1, 1), [1]);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var save = async () => await storage.SaveSnapshotAsync(Snapshot(2, 1), new MemoryStream([2]), cts.Token);

        await save.Should().ThrowAsync<OperationCanceledException>();
        (await storage.LoadAsync(Ct)).Snapshot.Should().Be(Snapshot(1, 1));
        (await ReadSnapshotAsync(storage)).Should().Equal(1);
    }

    [Fact]
    public async Task Stores_and_replaces_the_configuration()
    {
        var storage = await NewAsync();
        var first = new PersistedConfiguration("abc", Configuration(NodeId.New()));
        var second = new PersistedConfiguration("abc", Configuration(NodeId.New(), NodeId.New()));

        await storage.SaveConfigurationAsync(first, Ct);
        (await storage.LoadAsync(Ct)).Configuration.Should().Be(first);

        await storage.SaveConfigurationAsync(second, Ct);
        (await storage.LoadAsync(Ct)).Configuration.Should().Be(second);
    }

    [Fact]
    public async Task Locks_one_bootstrap_set_only()
    {
        var storage = await NewAsync();
        ImmutableSortedSet<NodeId> set = [NodeId.New(), NodeId.New(), NodeId.New()];

        await storage.SaveBootstrapLockAsync(set, Ct);
        await storage.SaveBootstrapLockAsync([.. set], Ct);
        var other = async () => await storage.SaveBootstrapLockAsync([.. set.Add(NodeId.New())], Ct);
        var empty = async () => await storage.SaveBootstrapLockAsync([], Ct);
        var zero = async () => await storage.SaveBootstrapLockAsync([default], Ct);

        await other.Should().ThrowAsync<InvalidOperationException>();
        await empty.Should().ThrowAsync<ArgumentException>();
        await zero.Should().ThrowAsync<ArgumentException>();
        (await storage.LoadAsync(Ct)).BootstrapLock!.SetEquals(set).Should().BeTrue();
    }

    [Fact]
    public async Task Wipe_erases_everything()
    {
        var storage = await NewAsync();
        await FillAsync(storage);

        await storage.WipeAsync(Ct);

        var state = await storage.LoadAsync(Ct);
        state.Should().Be(new RaftStorageState(0, null, 1, 0, 0, null, null, null));
        (await storage.OpenSnapshotAsync(Ct)).Should().BeNull();
        (await storage.ReadAsync(1, 10, Ct)).Should().BeEmpty();

        // A wiped node starts over: a lower term and another bootstrap set are fine now.
        await storage.SaveTermAndVoteAsync(1, null, Ct);
        await storage.SaveBootstrapLockAsync([NodeId.New()], Ct);
        await storage.AppendAsync([Entry(1, 1)], Ct);
    }

    [Fact]
    public async Task Calls_after_dispose_throw()
    {
        var storage = await NewAsync();
        await storage.DisposeAsync();
        await storage.DisposeAsync();

        var calls = new Func<Task>[]
        {
            async () => await storage.LoadAsync(Ct),
            async () => await storage.SaveTermAndVoteAsync(1, null, Ct),
            async () => await storage.AppendAsync([Entry(1, 1)], Ct),
            async () => await storage.TruncateFromAsync(1, Ct),
            async () => await storage.ReadAsync(1, 1, Ct),
            async () => await SaveSnapshotAsync(storage, Snapshot(1, 1), [1]),
            async () => await storage.OpenSnapshotAsync(Ct),
            async () => await storage.SaveConfigurationAsync(new PersistedConfiguration("abc", Configuration(NodeId.New())), Ct),
            async () => await storage.SaveBootstrapLockAsync([NodeId.New()], Ct),
            async () => await storage.WipeAsync(Ct),
        };

        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ObjectDisposedException>();
        }
    }

    [Fact]
    public async Task Concurrent_reads_see_a_consistent_log_while_appending()
    {
        var storage = await NewAsync();
        const int Total = 2_000;

        var writer = Task.Run(
            async () =>
            {
                for (var i = 1; i <= Total; i++)
                {
                    await storage.AppendAsync([Entry(i, 1 + (i / 100))], Ct);
                }
            },
            Ct);

        while (!writer.IsCompleted)
        {
            var state = await storage.LoadAsync(Ct);
            var read = await storage.ReadAsync(1, int.MaxValue, Ct);
            read.Count.Should().BeGreaterThanOrEqualTo((int)state.LastLogIndex);
            for (var i = 0; i < read.Count; i++)
            {
                read[i].Index.Should().Be(i + 1);
            }
        }

        await writer;
        (await storage.LoadAsync(Ct)).LastLogIndex.Should().Be(Total);
    }

    [Fact]
    public async Task Durable_storage_keeps_everything_across_a_restart()
    {
        var storage = await NewAsync();
        Assert.SkipUnless(storage.IsDurable, "The storage is not durable.");
        var (state, entries) = await FillAsync(storage);

        var reopened = await ReopenAsync(storage);
        reopened.Should().NotBeNull("a durable storage must override ReopenAsync");
        _storages.Add(reopened!);

        (await reopened!.LoadAsync(Ct)).Should().BeEquivalentTo(state);
        ShouldMatch(await reopened.ReadAsync(state.FirstLogIndex, 100, Ct), entries);
        (await ReadSnapshotAsync(reopened)).Should().Equal(4, 5, 6);
    }

    /// <summary>
    /// Creates a storage that is disposed after the test.
    /// </summary>
    /// <returns>The storage.</returns>
    protected async Task<IRaftStorage> NewAsync()
    {
        var storage = await CreateStorageAsync();
        _storages.Add(storage);
        return storage;
    }

    private static async Task<(RaftStorageState State, LogEntry[] Remaining)> FillAsync(IRaftStorage storage)
    {
        var entries = Entries(1, 1, 2, 2, 3);
        await storage.SaveTermAndVoteAsync(3, NodeId.New(), Ct);
        await storage.AppendAsync(entries, Ct);
        await SaveSnapshotAsync(storage, Snapshot(2, 1), [4, 5, 6]);
        await storage.SaveConfigurationAsync(new PersistedConfiguration("abc", Configuration(NodeId.New())), Ct);
        await storage.SaveBootstrapLockAsync([NodeId.New(), NodeId.New()], Ct);
        return (await storage.LoadAsync(Ct), entries[2..]);
    }

    private static LogEntry Entry(long index, long term) =>
        new(index, term, LogEntryKind.Command, Now.AddSeconds(index), new byte[] { (byte)index, (byte)term });

    private static LogEntry[] Entries(params long[] terms) =>
        [.. terms.Select((term, i) => Entry(i + 1, term))];

    private static ClusterConfiguration Configuration(params NodeId[] voters) => new(voters, [], []);

    private static SnapshotMetadata Snapshot(long index, long term) => new(index, term, ClusterConfiguration.Empty);

    private static async Task SaveSnapshotAsync(IRaftStorage storage, SnapshotMetadata metadata, byte[] data)
    {
        using var stream = new MemoryStream(data);
        await storage.SaveSnapshotAsync(metadata, stream, Ct);
    }

    private static async Task<byte[]> ReadSnapshotAsync(IRaftStorage storage)
    {
        await using var stream = await storage.OpenSnapshotAsync(Ct);
        stream.Should().NotBeNull();
        using var buffer = new MemoryStream();
        await stream!.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    private static void ShouldMatch(IReadOnlyList<LogEntry> actual, IReadOnlyList<LogEntry> expected)
    {
        actual.Select(e => (e.Index, e.Term, e.Kind, e.Timestamp, Payload: Convert.ToHexString(e.Payload.Span)))
            .Should().Equal(expected.Select(e => (e.Index, e.Term, e.Kind, e.Timestamp, Payload: Convert.ToHexString(e.Payload.Span))));
    }
}
