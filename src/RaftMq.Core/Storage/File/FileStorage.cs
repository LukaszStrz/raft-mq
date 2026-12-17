using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;

namespace RaftMq.Storage;

/// <summary>
/// An <see cref="IRaftStorage"/> that keeps a node's state in files in one directory, so that it
/// survives a restart.
/// </summary>
/// <remarks>
/// <para>
/// The directory holds a small metadata file (term, vote, configuration, bootstrap lock and which
/// snapshot is current), append-only log segment files and the current snapshot file. The metadata
/// file is replaced as a whole: the new content goes to a temporary file, which is forced to the disk
/// (<c>fsync</c>) and renamed over the old one, so a crash leaves either the old or the new version.
/// A new snapshot becomes current only when the metadata file names it.
/// </para>
/// <para>
/// Every log record carries a CRC-32C checksum. When the storage opens, it checks the log and cuts off
/// a torn or damaged record at the end of the last segment, and everything after it: a crash in the
/// middle of an append leaves such a tail, and the node never acknowledged those entries. Damage
/// anywhere else throws <see cref="InvalidDataException"/>, because entries the node acknowledged
/// would be lost.
/// </para>
/// <para>
/// With <see cref="FlushMode.Always"/> (the default), every write is on the disk when its task
/// completes. <see cref="FlushMode.MetadataOnly"/> leaves log writes to the operating system's cache.
/// </para>
/// <para>
/// One directory belongs to one node. The storage holds a lock file open while it is in use, so a
/// second <see cref="FileStorage"/> on the same directory fails to open, in this process or another.
/// The node id is not stored here: give a node the same id on every start (for example with
/// <see cref="NodeId.FromEnvironmentOrNew()"/>), or it will not recognize its own state.
/// </para>
/// <para>
/// Reads return new <see cref="LogEntry"/> instances with their own payloads. Writes are serialized;
/// reads run alongside them and see a write only once it completes.
/// </para>
/// </remarks>
public sealed class FileStorage : IRaftStorage
{
    private const string MetadataFileName = "meta";
    private const string LockFileName = "lock";
    private const string TempSuffix = ".tmp";
    private const string SegmentPrefix = "log-";
    private const string SegmentSuffix = ".seg";
    private const string SnapshotPrefix = "snapshot-";
    private const string SnapshotSuffix = ".snap";
    private const int MaxReadChunk = 4 * 1024 * 1024;

    private readonly string _directory;
    private readonly FlushMode _flushMode;
    private readonly long _segmentSize;
    private readonly FileStream _lockFile;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<LogSegment> _segments = [];
    private FileMetadata _metadata = FileMetadata.Empty;
    private long _firstLogIndex = 1;
    private long _lastLogIndex;
    private long _lastLogTerm;
    private long _nextSnapshotFileId;
    private bool _disposed;

    /// <summary>
    /// Opens the storage in <paramref name="directory"/>, creating the directory if it does not exist,
    /// and recovers the state stored there.
    /// </summary>
    /// <param name="directory">The directory, used by this storage alone.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="ArgumentException"><paramref name="directory"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="directory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="IOException">
    /// Another <see cref="FileStorage"/> has the directory open, or the files cannot be read or written.
    /// </exception>
    /// <exception cref="InvalidDataException">The stored state is damaged in a way that would lose acknowledged data.</exception>
    public FileStorage(string directory, FileStorageOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options ??= new FileStorageOptions();
        options.Validate();

        _directory = Path.GetFullPath(directory);
        _flushMode = options.FlushMode;
        _segmentSize = options.SegmentSize;

        if (!Directory.Exists(_directory))
        {
            Directory.CreateDirectory(_directory);
            if (Path.GetDirectoryName(_directory) is { } parent)
            {
                DirectorySync.Flush(parent);
            }
        }

        try
        {
            _lockFile = new FileStream(Path.Combine(_directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        }
        catch (IOException e)
        {
            throw new IOException($"The storage directory '{_directory}' is in use by another FileStorage.", e);
        }

        try
        {
            Recover();
        }
        catch
        {
            CloseFiles();
            throw;
        }
    }

    /// <inheritdoc/>
    /// <value>Always <see langword="true"/>.</value>
    public bool IsDurable => true;

    /// <summary>
    /// Gets the storage's directory, as a full path.
    /// </summary>
    public string DirectoryPath => _directory;

    private string MetadataPath => Path.Combine(_directory, MetadataFileName);

    /// <inheritdoc/>
    public ValueTask<RaftStorageState> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            return ValueTask.FromResult(new RaftStorageState(
                _metadata.CurrentTerm,
                _metadata.VotedFor,
                _firstLogIndex,
                _lastLogIndex,
                _lastLogTerm,
                _metadata.Snapshot,
                _metadata.Configuration,
                _metadata.BootstrapLock));
        }
    }

    /// <inheritdoc/>
    public async ValueTask SaveTermAndVoteAsync(long term, NodeId? votedFor, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(term);
        if (votedFor == default(NodeId))
        {
            throw new ArgumentException("The all-zero node id is not valid.", nameof(votedFor));
        }

        await UpdateMetadataAsync(
            current =>
            {
                if (term < current.CurrentTerm)
                {
                    throw new InvalidOperationException($"The term cannot go down from {current.CurrentTerm} to {term}.");
                }

                if (term == current.CurrentTerm && current.VotedFor is { } cast && votedFor != cast)
                {
                    throw new InvalidOperationException($"The node already voted for {cast} in term {term}.");
                }

                return term == current.CurrentTerm && votedFor == current.VotedFor
                    ? null
                    : current with { CurrentTerm = term, VotedFor = votedFor };
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask AppendAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        cancellationToken.ThrowIfCancellationRequested();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long expectedIndex;
            long minTerm;
            lock (_gate)
            {
                ThrowIfDisposed();
                expectedIndex = _lastLogIndex + 1;
                minTerm = _lastLogTerm;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i] ?? throw new ArgumentNullException(nameof(entries), $"Entry {i} is null.");
                if (entry.Index != expectedIndex)
                {
                    throw new ArgumentException($"Expected an entry at index {expectedIndex}, got {entry.Index}.", nameof(entries));
                }

                if (entry.Term < minTerm)
                {
                    throw new ArgumentException($"Entry {entry.Index} has term {entry.Term}, lower than the term {minTerm} before it.", nameof(entries));
                }

                expectedIndex++;
                minTerm = entry.Term;
            }

            if (entries.Count > 0)
            {
                AppendCore(entries);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask TruncateFromAsync(long index, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<LogSegment> removed = [];
            LogSegment? cut = null;
            lock (_gate)
            {
                ThrowIfDisposed();
                ArgumentOutOfRangeException.ThrowIfLessThan(index, _firstLogIndex);
                if (index > _lastLogIndex)
                {
                    return;
                }

                // Later segments go first, so that a crash part way leaves a contiguous log.
                while (_segments.Count > 0 && _segments[^1].FirstIndex >= index)
                {
                    removed.Add(_segments[^1]);
                    _segments.RemoveAt(_segments.Count - 1);
                }

                DeleteSegments(removed);
                if (_segments.Count > 0 && _segments[^1].LastIndex >= index)
                {
                    cut = _segments[^1];
                    var position = (int)(index - cut.FirstIndex);
                    var length = cut.Offsets[position];
                    cut.Offsets.RemoveRange(position, cut.Count - position);
                    cut.Length = length;
                    cut.LastTerm = ReadTerm(cut, position - 1);
                    cut.Stream.SetLength(length);
                }

                _lastLogIndex = index - 1;
                _lastLogTerm = LastTermOfLog();
            }

            if (removed.Count > 0)
            {
                DirectorySync.Flush(_directory);
            }

            if (cut is not null && _flushMode == FlushMode.Always)
            {
                cut.Flush();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<LogEntry>> ReadAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfLessThan(fromIndex, _firstLogIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(fromIndex, _lastLogIndex + 1);
            var count = (int)Math.Min(maxCount, _lastLogIndex - fromIndex + 1);
            var result = new List<LogEntry>(count);
            var index = fromIndex;
            while (result.Count < count)
            {
                var segment = FindSegment(index);
                var position = (int)(index - segment.FirstIndex);
                var available = Math.Min(count - result.Count, segment.Count - position);

                // Read a run of records in one call, up to a size limit but at least one record.
                var run = 1;
                var start = segment.Offsets[position];
                while (run < available && segment.EndOf(position + run) - start <= MaxReadChunk)
                {
                    run++;
                }

                ReadRun(segment, position, run, result);
                index += run;
            }

            return ValueTask.FromResult<IReadOnlyList<LogEntry>>(result);
        }
    }

    /// <inheritdoc/>
    public async ValueTask SaveSnapshotAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(data);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_metadata.Snapshot is { } current)
                {
                    if (metadata.LastIncludedIndex < current.LastIncludedIndex)
                    {
                        throw new ArgumentException(
                            $"The snapshot ends at index {metadata.LastIncludedIndex}, before the stored one at {current.LastIncludedIndex}.",
                            nameof(metadata));
                    }

                    if (metadata.LastIncludedIndex == current.LastIncludedIndex && metadata.LastIncludedTerm != current.LastIncludedTerm)
                    {
                        throw new ArgumentException(
                            $"The snapshot ends at index {metadata.LastIncludedIndex} in term {metadata.LastIncludedTerm}, but the stored one ends there in term {current.LastIncludedTerm}.",
                            nameof(metadata));
                    }
                }
            }

            var id = _nextSnapshotFileId++;
            var path = SnapshotPath(id);
            var temp = path + TempSuffix;
            try
            {
                var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await using (file.ConfigureAwait(false))
                {
                    await data.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                    await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
                DirectorySync.Flush(_directory);
            }
            catch
            {
                TryDelete(temp);
                TryDelete(path);
                throw;
            }

            // The metadata write is the commit point: until it names the new file, the old snapshot
            // is current, and a restart deletes the new file.
            var previous = _metadata;
            var updated = previous with { SnapshotFileId = id, Snapshot = metadata };
            try
            {
                WriteMetadata(updated);
            }
            catch
            {
                TryDelete(path);
                throw;
            }

            List<LogSegment> removed;
            lock (_gate)
            {
                _metadata = updated;
                removed = CompactLog();
            }

            if (removed.Count > 0)
            {
                DirectorySync.Flush(_directory);
            }

            if (previous.SnapshotFileId != 0)
            {
                // A reader may still have it open; on Windows it goes away when the reader closes it.
                TryDelete(SnapshotPath(previous.SnapshotFileId));
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    public ValueTask<Stream?> OpenSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            Stream? stream = _metadata.SnapshotFileId == 0
                ? null
                : new FileStream(SnapshotPath(_metadata.SnapshotFileId), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
            return ValueTask.FromResult(stream);
        }
    }

    /// <inheritdoc/>
    public async ValueTask SaveConfigurationAsync(PersistedConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        await UpdateMetadataAsync(current => current with { Configuration = configuration }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask SaveBootstrapLockAsync(ImmutableSortedSet<NodeId> lockedSet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockedSet);
        if (lockedSet.IsEmpty)
        {
            throw new ArgumentException("The locked set cannot be empty.", nameof(lockedSet));
        }

        if (lockedSet.Contains(default))
        {
            throw new ArgumentException("The all-zero node id is not valid.", nameof(lockedSet));
        }

        await UpdateMetadataAsync(
            current => current.BootstrapLock switch
            {
                { } locked when locked.SetEquals(lockedSet) => null,
                not null => throw new InvalidOperationException("The node already locked a different bootstrap set."),
                null => current with { BootstrapLock = lockedSet.WithComparer(null) },
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The wipe is atomic: it first stores empty metadata under a new epoch, and the files of the old
    /// epoch are deleted afterwards, or when the storage next opens if a crash comes in between.
    /// </remarks>
    public async ValueTask WipeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
            }

            var previous = _metadata;
            var wiped = FileMetadata.Empty with { Epoch = previous.Epoch + 1 };
            WriteMetadata(wiped);
            lock (_gate)
            {
                _metadata = wiped;
                DeleteSegments(_segments);
                _segments.Clear();
                _firstLogIndex = 1;
                _lastLogIndex = 0;
                _lastLogTerm = 0;
            }

            if (previous.SnapshotFileId != 0)
            {
                TryDelete(SnapshotPath(previous.SnapshotFileId));
            }

            DirectorySync.Flush(_directory);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>Waits for a write in progress to finish, then closes the files.</remarks>
    public async ValueTask DisposeAsync()
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CloseFiles();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool TryParseName(string name, string prefix, string suffix, out ReadOnlySpan<char> body)
    {
        body = default;
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        body = name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length);
        return true;
    }

    private static bool TryParseHex(ReadOnlySpan<char> text, out long value)
    {
        value = 0;
        return text.Length == 16
            && long.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
            && value >= 0;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left behind; the next open deletes it.
        }
    }

    private static long ReadTerm(LogSegment segment, int position)
    {
        Span<byte> body = stackalloc byte[16];
        RandomAccess.Read(segment.Stream.SafeFileHandle, body, segment.Offsets[position] + FileStorageFormat.RecordHeaderSize);
        return FileStorageFormat.ReadIndexAndTerm(body).Term;
    }

    private static void ReadRun(LogSegment segment, int position, int count, List<LogEntry> result)
    {
        var start = segment.Offsets[position];
        var length = (int)(segment.EndOf(position + count - 1) - start);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var span = buffer.AsSpan(0, length);
            if (RandomAccess.Read(segment.Stream.SafeFileHandle, span, start) != length)
            {
                throw new InvalidDataException($"The log segment '{segment.Path}' is shorter than expected.");
            }

            for (var i = 0; i < count; i++)
            {
                var offset = (int)(segment.Offsets[position + i] - start);
                var recordEnd = (int)(segment.EndOf(position + i) - start);
                var (bodyLength, checksum) = FileStorageFormat.ReadRecordHeader(span[offset..]);

                // The record's extent is known from the startup scan, so its length must match it
                // exactly; a header damaged since then must not slice past the record.
                if (bodyLength != (uint)(recordEnd - offset - FileStorageFormat.RecordHeaderSize))
                {
                    throw new InvalidDataException($"The log segment '{segment.Path}' is damaged at offset {start + offset}.");
                }

                var body = span.Slice(offset + FileStorageFormat.RecordHeaderSize, (int)bodyLength);
                if (!FileStorageFormat.TryCheckRecordBody(body, checksum, out var index, out _) || index != segment.FirstIndex + position + i)
                {
                    throw new InvalidDataException($"The log segment '{segment.Path}' is damaged at offset {start + offset}.");
                }

                result.Add(FileStorageFormat.ReadRecordBody(body));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask UpdateMetadataAsync(Func<FileMetadata, FileMetadata?> update, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            FileMetadata current;
            lock (_gate)
            {
                ThrowIfDisposed();
                current = _metadata;
            }

            if (update(current) is not { } updated)
            {
                return;
            }

            WriteMetadata(updated);
            lock (_gate)
            {
                _metadata = updated;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Replaces the metadata file atomically and forces it to the disk, whatever the flush mode.
    /// </summary>
    private void WriteMetadata(FileMetadata metadata)
    {
        var bytes = FileStorageFormat.EncodeMetadata(metadata);
        var temp = MetadataPath + TempSuffix;
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }

        File.Move(temp, MetadataPath, overwrite: true);
        DirectorySync.Flush(_directory);
    }

    /// <summary>
    /// Writes entries that continue the log. Called by the single writer with the entries checked.
    /// Readers see the entries only once they are written (and flushed, with <see cref="FlushMode.Always"/>).
    /// </summary>
    private void AppendCore(IReadOnlyList<LogEntry> entries)
    {
        var tail = _segments.Count > 0 ? _segments[^1] : null;
        var created = new List<LogSegment>();
        var writes = new List<(LogSegment Segment, List<long> Offsets, long Length, long LastTerm)>();
        var buffer = new ArrayBufferWriter<byte>();
        var segment = tail;
        var offsets = new List<long>();
        var length = tail?.Length ?? 0;
        var count = tail?.Count ?? 0;
        var chunkStart = length;
        long lastTerm = 0;

        void WriteChunk()
        {
            if (buffer.WrittenCount == 0)
            {
                return;
            }

            RandomAccess.Write(segment!.Stream.SafeFileHandle, buffer.WrittenSpan, chunkStart);
            writes.Add((segment, offsets, length, lastTerm));
            buffer.ResetWrittenCount();
        }

        try
        {
            foreach (var entry in entries)
            {
                var size = FileStorageFormat.RecordSize(entry);
                if (segment is null || (count > 0 && length + size > _segmentSize))
                {
                    if (segment is not null)
                    {
                        // A finished segment is always flushed, so that only the last one can have a torn tail.
                        WriteChunk();
                        segment.Flush();
                    }

                    segment = CreateSegment(entry.Index);
                    created.Add(segment);
                    offsets = [];
                    length = segment.Length;
                    count = 0;
                    chunkStart = length;
                }

                FileStorageFormat.WriteRecord(entry, buffer.GetSpan(size)[..size]);
                buffer.Advance(size);
                offsets.Add(length);
                length += size;
                count++;
                lastTerm = entry.Term;
            }

            WriteChunk();
            if (_flushMode == FlushMode.Always)
            {
                segment!.Flush();
            }
        }
        catch
        {
            // Put the files back as readers know them; the node stops on a failed write anyway.
            try
            {
                tail?.Stream.SetLength(tail.Length);
            }
            catch (IOException)
            {
                // The next open cuts the partial records off as a torn tail.
            }

            foreach (var file in created)
            {
                file.Dispose();
                TryDelete(file.Path);
            }

            throw;
        }

        lock (_gate)
        {
            foreach (var (written, newOffsets, newLength, newLastTerm) in writes)
            {
                written.Offsets.AddRange(newOffsets);
                written.Length = newLength;
                written.LastTerm = newLastTerm;
            }

            _segments.AddRange(created);
            _lastLogIndex = entries[^1].Index;
            _lastLogTerm = entries[^1].Term;
        }
    }

    private LogSegment CreateSegment(long firstIndex)
    {
        var path = SegmentPath(_metadata.Epoch, firstIndex);
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 0);
        try
        {
            RandomAccess.Write(stream.SafeFileHandle, FileStorageFormat.SegmentMagic, 0);
            DirectorySync.Flush(_directory);
            return new LogSegment(path, firstIndex, stream);
        }
        catch
        {
            stream.Dispose();
            TryDelete(path);
            throw;
        }
    }

    private LogSegment FindSegment(long index)
    {
        int low = 0, high = _segments.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_segments[mid].FirstIndex <= index)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return _segments[low];
    }

    private long LastTermOfLog() =>
        _segments.Count > 0 ? _segments[^1].LastTerm : _metadata.Snapshot?.LastIncludedTerm ?? 0;

    /// <summary>
    /// Fits the log to the current snapshot, as <see cref="IRaftStorage.SaveSnapshotAsync"/> describes:
    /// if the log holds the snapshot's last entry with the same term, or starts right after the
    /// snapshot, the entries after it are kept; otherwise the whole log is discarded. Segments with no
    /// entry after the snapshot are deleted. Runs after every snapshot and when the storage opens, so a
    /// crash between storing a snapshot and compacting the log changes nothing.
    /// </summary>
    /// <returns>The segments deleted.</returns>
    private List<LogSegment> CompactLog()
    {
        var removed = new List<LogSegment>();
        if (_metadata.Snapshot is not { } snapshot)
        {
            if (_segments.Count > 0 && _segments[0].FirstIndex != 1)
            {
                throw new InvalidDataException($"The log starts at index {_segments[0].FirstIndex}, but there is no snapshot before it.");
            }

            _firstLogIndex = 1;
        }
        else
        {
            var last = snapshot.LastIncludedIndex;
            if (_segments.Count > 0)
            {
                var first = _segments[0].FirstIndex;
                if (first > last + 1)
                {
                    throw new InvalidDataException($"The log starts at index {first}, after a gap following the snapshot at {last}.");
                }

                var keep = first == last + 1
                    || (_segments[^1].LastIndex >= last && TermAt(last) == snapshot.LastIncludedTerm);
                while (_segments.Count > 0 && (!keep || _segments[0].LastIndex <= last))
                {
                    removed.Add(_segments[0]);
                    _segments.RemoveAt(0);
                }
            }

            _firstLogIndex = last + 1;
        }

        DeleteSegments(removed);
        _lastLogIndex = _segments.Count > 0 ? _segments[^1].LastIndex : _firstLogIndex - 1;
        _lastLogTerm = LastTermOfLog();
        return removed;
    }

    private long TermAt(long index)
    {
        var segment = FindSegment(index);
        return ReadTerm(segment, (int)(index - segment.FirstIndex));
    }

    private static void DeleteSegments(List<LogSegment> segments)
    {
        foreach (var segment in segments)
        {
            segment.Dispose();
            File.Delete(segment.Path);
        }
    }

    /// <summary>
    /// Reads the metadata, deletes files left over from interrupted writes or older epochs, checks the
    /// log and cuts off a torn tail, then fits the log to the snapshot.
    /// </summary>
    private void Recover()
    {
        if (File.Exists(MetadataPath))
        {
            _metadata = FileStorageFormat.DecodeMetadata(File.ReadAllBytes(MetadataPath));
        }

        var changed = false;
        var segmentFiles = new SortedList<long, string>();
        foreach (var path in Directory.EnumerateFiles(_directory))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(TempSuffix, StringComparison.Ordinal))
            {
                File.Delete(path);
                changed = true;
            }
            else if (TryParseName(name, SegmentPrefix, SegmentSuffix, out var body)
                && body.Length == 33 && body[16] == '-'
                && TryParseHex(body[..16], out var epoch) && TryParseHex(body[17..], out var first))
            {
                if (epoch == _metadata.Epoch)
                {
                    segmentFiles.Add(first, path);
                }
                else
                {
                    File.Delete(path);
                    changed = true;
                }
            }
            else if (TryParseName(name, SnapshotPrefix, SnapshotSuffix, out body) && TryParseHex(body, out var id)
                && id != _metadata.SnapshotFileId)
            {
                File.Delete(path);
                changed = true;
            }
        }

        if (_metadata.SnapshotFileId != 0 && !File.Exists(SnapshotPath(_metadata.SnapshotFileId)))
        {
            throw new InvalidDataException($"The snapshot file '{SnapshotPath(_metadata.SnapshotFileId)}' is missing.");
        }

        _nextSnapshotFileId = _metadata.SnapshotFileId + 1;

        long previousTerm = 0;
        long expected = segmentFiles.Count > 0 ? segmentFiles.Keys[0] : 0;
        for (var i = 0; i < segmentFiles.Count; i++)
        {
            var first = segmentFiles.Keys[i];
            var isLast = i == segmentFiles.Count - 1;
            if (first != expected)
            {
                throw new InvalidDataException($"The log has a gap: expected a segment starting at index {expected}, found {first}.");
            }

            var segment = OpenSegment(segmentFiles.Values[i], first, isLast, ref previousTerm, ref changed);
            if (segment is null)
            {
                continue;
            }

            _segments.Add(segment);
            expected = segment.LastIndex + 1;
        }

        if (CompactLog().Count > 0)
        {
            changed = true;
        }

        if (changed)
        {
            DirectorySync.Flush(_directory);
        }
    }

    /// <summary>
    /// Opens a segment and indexes its records. In the last segment, the first torn or invalid record
    /// and everything after it are cut off, and a segment left with no records is deleted.
    /// </summary>
    private LogSegment? OpenSegment(string path, long firstIndex, bool isLast, ref long previousTerm, ref bool changed)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 0);
        var segment = new LogSegment(path, firstIndex, stream);
        try
        {
            var handle = stream.SafeFileHandle;
            var fileLength = RandomAccess.GetLength(handle);
            Span<byte> magic = stackalloc byte[FileStorageFormat.SegmentMagic.Length];
            if (fileLength >= magic.Length)
            {
                RandomAccess.Read(handle, magic, 0);
                if (!magic.SequenceEqual(FileStorageFormat.SegmentMagic))
                {
                    throw new InvalidDataException($"'{path}' is not a raft-mq log segment.");
                }

                ScanRecords(segment, fileLength, ref previousTerm);
            }

            if (segment.Count == 0)
            {
                if (!isLast)
                {
                    throw new InvalidDataException($"The log segment '{path}' holds no valid records.");
                }

                segment.Dispose();
                File.Delete(path);
                changed = true;
                return null;
            }

            if (segment.Length < fileLength)
            {
                if (!isLast)
                {
                    throw new InvalidDataException($"The log segment '{path}' is damaged at offset {segment.Length}.");
                }

                stream.SetLength(segment.Length);
                segment.Flush();
            }

            return segment;
        }
        catch
        {
            segment.Dispose();
            throw;
        }
    }

    private static void ScanRecords(LogSegment segment, long fileLength, ref long previousTerm)
    {
        var handle = segment.Stream.SafeFileHandle;
        var expectedIndex = segment.FirstIndex;
        var offset = segment.Length;
        Span<byte> header = stackalloc byte[FileStorageFormat.RecordHeaderSize];
        while (fileLength - offset >= FileStorageFormat.RecordHeaderSize)
        {
            RandomAccess.Read(handle, header, offset);
            var (bodyLength, checksum) = FileStorageFormat.ReadRecordHeader(header);
            var available = fileLength - offset - FileStorageFormat.RecordHeaderSize;
            if (bodyLength < FileStorageFormat.RecordFixedBodySize || bodyLength > available || bodyLength > int.MaxValue)
            {
                return;
            }

            var buffer = ArrayPool<byte>.Shared.Rent((int)bodyLength);
            try
            {
                var body = buffer.AsSpan(0, (int)bodyLength);
                if (RandomAccess.Read(handle, body, offset + FileStorageFormat.RecordHeaderSize) != body.Length
                    || !FileStorageFormat.TryCheckRecordBody(body, checksum, out var index, out var term)
                    || index != expectedIndex || term < previousTerm)
                {
                    return;
                }

                segment.Offsets.Add(offset);
                offset += FileStorageFormat.RecordHeaderSize + bodyLength;
                segment.Length = offset;
                segment.LastTerm = term;
                previousTerm = term;
                expectedIndex++;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private string SegmentPath(long epoch, long firstIndex) =>
        Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"{SegmentPrefix}{epoch:x16}-{firstIndex:x16}{SegmentSuffix}"));

    private string SnapshotPath(long id) =>
        Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"{SnapshotPrefix}{id:x16}{SnapshotSuffix}"));

    private void CloseFiles()
    {
        foreach (var segment in _segments)
        {
            segment.Dispose();
        }

        _segments.Clear();
        _lockFile.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
