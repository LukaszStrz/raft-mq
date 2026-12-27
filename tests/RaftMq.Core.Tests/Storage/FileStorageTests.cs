using System.Buffers.Binary;
using RaftMq.Hosting;
using RaftMq.Storage;

namespace RaftMq.Tests.Storage;

/// <summary>
/// A directory under the system's temp folder, deleted when disposed.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "raftmq-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Sub(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file is still open somewhere; the OS cleans the temp folder eventually.
        }
    }
}

public sealed class FileStorageContractTests : RaftStorageContractTests
{
    private readonly TempDirectory _root = new();

    protected override ValueTask<IRaftStorage> CreateStorageAsync() =>
        ValueTask.FromResult<IRaftStorage>(new FileStorage(_root.Sub(Guid.NewGuid().ToString("N"))));

    protected override async ValueTask<IRaftStorage?> ReopenAsync(IRaftStorage storage)
    {
        var directory = ((FileStorage)storage).DirectoryPath;
        await storage.DisposeAsync();
        return new FileStorage(directory);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _root.Dispose();
    }
}

/// <summary>
/// What only <see cref="FileStorage"/> does: recovery from torn and damaged files, segments, and
/// crashes between the steps of a snapshot or a wipe.
/// </summary>
public sealed class FileStorageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(2));

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempDirectory _directory = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Dir => _directory.Path;

    public void Dispose() => _directory.Dispose();

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("//")]
    public async Task Creates_its_directory_for_the_owner_only(string suffix)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes.");
            return;
        }

        var parent = _directory.Sub("parent");
        var directory = Path.Combine(parent, "node");
        var other = Directory.CreateDirectory(_directory.Sub("other"));

        await using (new FileStorage(directory + suffix))
        {
            File.GetUnixFileMode(directory).Should().Be(OwnerOnly);
            File.GetUnixFileMode(parent).Should().Be(other.UnixFileMode, "only the storage's own directory is private");
        }
    }

    [Fact]
    public async Task Keeps_the_mode_of_a_directory_that_exists()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes.");
            return;
        }

        var mode = OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        var directory = _directory.Sub("shared");
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, mode);

        await using (new FileStorage(directory))
        {
            File.GetUnixFileMode(directory).Should().Be(mode);
        }
    }

    [Fact]
    public void The_hosts_node_id_file_creates_the_directory_for_the_owner_only_too()
    {
        // The host writes this file before it opens the storage, so it is what creates the directory.
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no Unix file modes.");
            return;
        }

        var directory = _directory.Sub("hosted");

        NodeIdFile.Write(Path.Combine(directory, NodeIdFile.FileName), NodeId.New());

        File.GetUnixFileMode(directory).Should().Be(OwnerOnly);
    }

    [Fact]
    public async Task Is_durable_and_keeps_its_state_across_a_restart()
    {
        var voter = NodeId.New();
        await using (var storage = Open())
        {
            storage.IsDurable.Should().BeTrue();
            await storage.SaveTermAndVoteAsync(4, voter, Ct);
            await storage.AppendAsync(Entries(1, 1, 2, 4), Ct);
        }

        await using var reopened = Open();
        var state = await reopened.LoadAsync(Ct);
        state.CurrentTerm.Should().Be(4);
        state.VotedFor.Should().Be(voter);
        state.LastLogIndex.Should().Be(4);
        state.LastLogTerm.Should().Be(4);
        ShouldMatch(await reopened.ReadAsync(1, 10, Ct), Entries(1, 1, 2, 4));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(30)]
    public async Task Torn_last_record_is_cut_off_on_open(int bytesLost)
    {
        await using (var storage = Open())
        {
            await storage.AppendAsync(Entries(1, 1, 1), Ct);
        }

        var segment = SegmentFiles().Single();
        using (var file = new FileStream(segment, FileMode.Open))
        {
            file.SetLength(file.Length - bytesLost);
        }

        await using var reopened = Open();
        (await reopened.LoadAsync(Ct)).LastLogIndex.Should().Be(2, "the third record lost its end");
        ShouldMatch(await reopened.ReadAsync(1, 10, Ct), Entries(1, 1));

        await reopened.AppendAsync([Entry(3, 2)], Ct);
        ShouldMatch(await reopened.ReadAsync(3, 1, Ct), [Entry(3, 2)]);
    }

    [Fact]
    public async Task Damaged_last_record_is_cut_off_on_open()
    {
        await using (var storage = Open())
        {
            await storage.AppendAsync(Entries(1, 1, 1), Ct);
        }

        var segment = SegmentFiles().Single();
        var bytes = await File.ReadAllBytesAsync(segment, Ct);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(segment, bytes, Ct);

        await using var reopened = Open();
        (await reopened.LoadAsync(Ct)).LastLogIndex.Should().Be(2);
        new FileInfo(segment).Length.Should().BeLessThan(bytes.Length, "the damaged record is removed from the file");
    }

    [Fact]
    public async Task Garbage_after_the_last_record_is_cut_off_on_open()
    {
        await using (var storage = Open())
        {
            await storage.AppendAsync(Entries(1, 1), Ct);
        }

        var segment = SegmentFiles().Single();
        var length = new FileInfo(segment).Length;
        await File.AppendAllTextAsync(segment, "not a record", Ct);

        await using var reopened = Open();
        (await reopened.LoadAsync(Ct)).LastLogIndex.Should().Be(2);
        new FileInfo(segment).Length.Should().Be(length);
    }

    [Fact]
    public async Task Last_segment_with_a_torn_header_is_deleted_on_open()
    {
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await storage.AppendAsync(Entries(1, 1), Ct);
        }

        var torn = Path.Combine(Dir, $"log-{0:x16}-{3:x16}.seg");
        await File.WriteAllBytesAsync(torn, "RMQ"u8.ToArray(), Ct);

        await using var reopened = Open();
        (await reopened.LoadAsync(Ct)).LastLogIndex.Should().Be(2);
        File.Exists(torn).Should().BeFalse();
    }

    [Fact]
    public async Task Damage_before_the_last_segment_fails_the_open()
    {
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await storage.AppendAsync(Entries(Enumerable.Repeat(1L, 40).ToArray(), payloadBytes: 500), Ct);
        }

        var segments = SegmentFiles();
        segments.Should().HaveCountGreaterThan(2);
        var bytes = await File.ReadAllBytesAsync(segments[0], Ct);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(segments[0], bytes, Ct);

        var open = () => Open();

        open.Should().Throw<InvalidDataException>("acknowledged entries after the damage would be lost");
    }

    [Theory]
    [InlineData(uint.MaxValue)]
    [InlineData(1u)]
    [InlineData(100u)]
    public async Task Record_length_damaged_after_the_open_fails_the_read(uint damagedLength)
    {
        // Windows refuses a second writer while the storage holds the segment open.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The segment cannot be written while it is open.");

        await using var storage = Open();
        await storage.AppendAsync(Entries(1, 1, 1), Ct);

        // Entries of 2-byte payloads make records of equal size; overwrite the second one's length.
        var recordSize = FileStorageFormat.RecordHeaderSize + FileStorageFormat.RecordFixedBodySize + 2;
        var lengthBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, damagedLength);
        await using (var file = new FileStream(SegmentFiles().Single(), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            file.Position = FileStorageFormat.SegmentMagic.Length + recordSize;
            await file.WriteAsync(lengthBytes, Ct);
        }

        var read = async () => await storage.ReadAsync(1, 3, Ct);

        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Log_spans_segments_and_truncation_deletes_the_later_ones()
    {
        var entries = Entries(Enumerable.Repeat(1L, 40).ToArray(), payloadBytes: 500);
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await storage.AppendAsync(entries[..20], Ct);
            await storage.AppendAsync(entries[20..], Ct);
            ShouldMatch(await storage.ReadAsync(1, 100, Ct), entries);
        }

        var before = SegmentFiles();
        before.Should().HaveCountGreaterThan(3, "each segment holds about seven entries");

        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            ShouldMatch(await storage.ReadAsync(1, 100, Ct), entries);
            await storage.TruncateFromAsync(10, Ct);
            ShouldMatch(await storage.ReadAsync(1, 100, Ct), entries[..9]);
        }

        SegmentFiles().Should().HaveCountLessThan(before.Length);
        await using var reopened = Open(segmentSize: FileStorageOptions.MinSegmentSize);
        var state = await reopened.LoadAsync(Ct);
        state.LastLogIndex.Should().Be(9);
        state.LastLogTerm.Should().Be(1);
        await reopened.AppendAsync([Entry(10, 2)], Ct);
        (await reopened.ReadAsync(10, 1, Ct)).Single().Term.Should().Be(2);
    }

    [Fact]
    public async Task Entry_larger_than_a_segment_gets_a_segment_of_its_own()
    {
        var big = new LogEntry(2, 1, LogEntryKind.Command, Now, new byte[10_000]);
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await storage.AppendAsync([Entry(1, 1), big, Entry(3, 1)], Ct);
        }

        SegmentFiles().Should().HaveCount(3);
        await using var reopened = Open(segmentSize: FileStorageOptions.MinSegmentSize);
        ShouldMatch(await reopened.ReadAsync(1, 10, Ct), [Entry(1, 1), big, Entry(3, 1)]);
    }

    [Fact]
    public async Task Snapshot_deletes_the_segments_it_covers()
    {
        var entries = Entries(Enumerable.Repeat(1L, 40).ToArray(), payloadBytes: 500);
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await storage.AppendAsync(entries, Ct);
            var before = SegmentFiles().Length;

            await SaveSnapshotAsync(storage, new SnapshotMetadata(30, 1, ClusterConfiguration.Empty), [1, 2]);

            SegmentFiles().Length.Should().BeLessThan(before);
            ShouldMatch(await storage.ReadAsync(31, 100, Ct), entries[30..]);
        }

        await using var reopened = Open(segmentSize: FileStorageOptions.MinSegmentSize);
        var state = await reopened.LoadAsync(Ct);
        state.FirstLogIndex.Should().Be(31);
        state.LastLogIndex.Should().Be(40);
        ShouldMatch(await reopened.ReadAsync(31, 100, Ct), entries[30..]);
        (await ReadSnapshotAsync(reopened)).Should().Equal(1, 2);
        Directory.GetFiles(Dir, "snapshot-*").Should().ContainSingle();
    }

    [Fact]
    public async Task Crash_after_a_snapshot_before_compaction_recovers_the_same_state()
    {
        var entries = Entries(Enumerable.Repeat(1L, 40).ToArray(), payloadBytes: 500);
        var stash = _directory.Sub("stash");
        Directory.CreateDirectory(stash);
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await storage.AppendAsync(entries, Ct);
        }

        // Copied while closed: Windows does not let another reader share a file open for writing.
        CopySegments(Dir, stash);
        RaftStorageState expected;
        await using (var storage = Open(segmentSize: FileStorageOptions.MinSegmentSize))
        {
            await SaveSnapshotAsync(storage, new SnapshotMetadata(30, 1, ClusterConfiguration.Empty), [9]);
            expected = await storage.LoadAsync(Ct);
        }

        // Bring back the segments the snapshot deleted, as if the process died right after storing it.
        CopySegments(stash, Dir);

        await using var reopened = Open(segmentSize: FileStorageOptions.MinSegmentSize);
        (await reopened.LoadAsync(Ct)).Should().BeEquivalentTo(expected);
        ShouldMatch(await reopened.ReadAsync(31, 100, Ct), entries[30..]);
    }

    [Fact]
    public async Task Snapshot_written_but_not_stored_is_discarded_on_open()
    {
        await using (var storage = Open())
        {
            await SaveSnapshotAsync(storage, new SnapshotMetadata(5, 1, ClusterConfiguration.Empty), [1]);
        }

        // A later snapshot file the metadata never named, and a half-written one.
        await File.WriteAllBytesAsync(Path.Combine(Dir, $"snapshot-{9:x16}.snap"), [7], Ct);
        await File.WriteAllBytesAsync(Path.Combine(Dir, $"snapshot-{10:x16}.snap.tmp"), [8], Ct);

        await using var reopened = Open();
        (await ReadSnapshotAsync(reopened)).Should().Equal(1);
        Directory.GetFiles(Dir, "snapshot-*").Should().ContainSingle();
    }

    [Fact]
    public async Task Open_snapshot_stream_survives_a_newer_snapshot()
    {
        await using var storage = Open();
        await SaveSnapshotAsync(storage, new SnapshotMetadata(5, 1, ClusterConfiguration.Empty), [1, 2, 3]);
        await using var old = await storage.OpenSnapshotAsync(Ct);

        await SaveSnapshotAsync(storage, new SnapshotMetadata(6, 1, ClusterConfiguration.Empty), [4]);

        using var buffer = new MemoryStream();
        await old!.CopyToAsync(buffer, Ct);
        buffer.ToArray().Should().Equal(1, 2, 3);
        (await ReadSnapshotAsync(storage)).Should().Equal(4);
    }

    [Fact]
    public async Task Wipe_is_atomic_even_if_old_files_survive_a_crash()
    {
        var stash = _directory.Sub("stash");
        Directory.CreateDirectory(stash);
        await using (var storage = Open())
        {
            await storage.SaveTermAndVoteAsync(3, NodeId.New(), Ct);
            await storage.AppendAsync(Entries(1, 2, 3), Ct);
        }

        CopySegments(Dir, stash);
        await using (var storage = Open())
        {
            await storage.WipeAsync(Ct);
            (await storage.LoadAsync(Ct)).LastLogIndex.Should().Be(0);
            SegmentFiles().Should().BeEmpty();
        }

        CopySegments(stash, Dir);

        await using var reopened = Open();
        var state = await reopened.LoadAsync(Ct);
        state.CurrentTerm.Should().Be(0);
        state.VotedFor.Should().BeNull();
        state.LastLogIndex.Should().Be(0);
        SegmentFiles().Should().BeEmpty("segments from before the wipe are deleted on open");
        await reopened.AppendAsync(Entries(5), Ct);
        ShouldMatch(await reopened.ReadAsync(1, 10, Ct), Entries(5));
    }

    [Fact]
    public async Task Second_storage_on_the_same_directory_fails_to_open()
    {
        await using var storage = Open();

        var second = () => Open();

        second.Should().Throw<IOException>().WithMessage("*in use*");
        await storage.DisposeAsync();
        await using var afterClose = Open();
    }

    [Fact]
    public async Task Damaged_metadata_fails_the_open()
    {
        await using (var storage = Open())
        {
            await storage.SaveTermAndVoteAsync(2, null, Ct);
        }

        var path = Path.Combine(Dir, "meta");
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, Ct);

        var open = () => Open();

        open.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Interrupted_metadata_write_leaves_the_previous_metadata()
    {
        await using (var storage = Open())
        {
            await storage.SaveTermAndVoteAsync(2, null, Ct);
        }

        await File.WriteAllBytesAsync(Path.Combine(Dir, "meta.tmp"), "RMQMETA1 torn"u8.ToArray(), Ct);

        await using var reopened = Open();
        (await reopened.LoadAsync(Ct)).CurrentTerm.Should().Be(2);
        File.Exists(Path.Combine(Dir, "meta.tmp")).Should().BeFalse();
    }

    [Fact]
    public async Task Metadata_keeps_configuration_lock_and_snapshot_configuration()
    {
        var a = NodeId.New();
        var b = NodeId.New();
        var c = NodeId.New();
        var configuration = new ClusterConfiguration([a, b], [c], [NodeId.New()]);
        await using (var storage = Open())
        {
            await storage.SaveConfigurationAsync(new PersistedConfiguration("incarnation-é", configuration), Ct);
            await storage.SaveBootstrapLockAsync([a, b, c], Ct);
            await SaveSnapshotAsync(storage, new SnapshotMetadata(3, 2, configuration), []);
        }

        await using var reopened = Open();
        var state = await reopened.LoadAsync(Ct);
        state.Configuration!.Incarnation.Should().Be("incarnation-é");
        state.Configuration.Configuration.Should().Be(configuration);
        state.Snapshot!.Configuration.Should().Be(configuration);
        state.BootstrapLock!.SetEquals([a, b, c]).Should().BeTrue();
        (await ReadSnapshotAsync(reopened)).Should().BeEmpty();
    }

    [Fact]
    public async Task Metadata_only_flush_mode_keeps_everything_across_a_clean_restart()
    {
        await using (var storage = Open(flushMode: FlushMode.MetadataOnly))
        {
            await storage.SaveTermAndVoteAsync(1, null, Ct);
            await storage.AppendAsync(Entries(1, 1, 1), Ct);
            await storage.TruncateFromAsync(3, Ct);
        }

        await using var reopened = Open(flushMode: FlushMode.MetadataOnly);
        ShouldMatch(await reopened.ReadAsync(1, 10, Ct), Entries(1, 1));
    }

    [Fact]
    public void Options_are_validated()
    {
        var tooSmall = () => new FileStorage(Dir, new FileStorageOptions { SegmentSize = 100 });
        var unknownMode = () => new FileStorage(Dir, new FileStorageOptions { FlushMode = (FlushMode)7 });
        var noDirectory = () => new FileStorage(" ");

        tooSmall.Should().Throw<ArgumentOutOfRangeException>();
        unknownMode.Should().Throw<ArgumentOutOfRangeException>();
        noDirectory.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Creates_a_missing_directory()
    {
        var nested = _directory.Sub("a/b");

        await using var storage = new FileStorage(nested);

        Directory.Exists(nested).Should().BeTrue();
        storage.DirectoryPath.Should().Be(Path.GetFullPath(nested));
    }

    private FileStorage Open(long segmentSize = 64 * 1024 * 1024, FlushMode flushMode = FlushMode.Always) =>
        new(Dir, new FileStorageOptions { SegmentSize = segmentSize, FlushMode = flushMode });

    private string[] SegmentFiles() => [.. Directory.GetFiles(Dir, "log-*.seg").Order(StringComparer.Ordinal)];

    private static void CopySegments(string from, string to)
    {
        foreach (var file in Directory.GetFiles(from, "log-*.seg"))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static LogEntry Entry(long index, long term, int payloadBytes = 2)
    {
        var payload = new byte[payloadBytes];
        payload.AsSpan().Fill((byte)index);
        return new LogEntry(index, term, LogEntryKind.Command, Now.AddSeconds(index), payload);
    }

    private static LogEntry[] Entries(params long[] terms) => Entries(terms, 2);

    private static LogEntry[] Entries(long[] terms, int payloadBytes) =>
        [.. terms.Select((term, i) => Entry(i + 1, term, payloadBytes))];

    private static async Task SaveSnapshotAsync(FileStorage storage, SnapshotMetadata metadata, byte[] data)
    {
        using var stream = new MemoryStream(data);
        await storage.SaveSnapshotAsync(metadata, stream, Ct);
    }

    private static async Task<byte[]> ReadSnapshotAsync(FileStorage storage)
    {
        await using var stream = await storage.OpenSnapshotAsync(Ct);
        stream.Should().NotBeNull();
        using var buffer = new MemoryStream();
        await stream!.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    private static void ShouldMatch(IReadOnlyList<LogEntry> actual, IReadOnlyList<LogEntry> expected)
    {
        actual.Select(e => (e.Index, e.Term, e.Kind, e.Timestamp, e.Timestamp.Offset, Payload: Convert.ToHexString(e.Payload.Span)))
            .Should().Equal(expected.Select(e => (e.Index, e.Term, e.Kind, e.Timestamp, e.Timestamp.Offset, Payload: Convert.ToHexString(e.Payload.Span))));
    }
}

public sealed class DirectorySyncTests
{
    [Fact]
    public void Syncs_a_directory_through_libc_on_unix()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows needs no directory sync.");
        using var directory = new TempDirectory();

        DirectorySync.Flush(directory.Path);

        DirectorySync.IsSupported.Should().BeTrue("libc loads, so new and renamed files are made durable");
        var missing = () => DirectorySync.Flush(directory.Sub("missing"));
        missing.Should().Throw<IOException>();
    }
}
