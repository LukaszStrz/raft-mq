using System.Collections.Immutable;

namespace RaftMq.Storage;

/// <summary>
/// An <see cref="IRaftStorage"/> that keeps everything in process memory, for tests and the sample.
/// Nothing survives a restart, so a node using it rejoins as a new node every time it starts.
/// </summary>
/// <remarks>
/// Every write completes synchronously. Appended entries and snapshot data are copied, so the
/// caller may reuse its buffers. <see cref="ReadAsync"/> returns the stored <see cref="LogEntry"/>
/// instances without copying: they are immutable and their payloads are read-only, so callers share
/// them safely.
/// </remarks>
public sealed class InMemoryStorage : IRaftStorage
{
    private readonly Lock _gate = new();
    private readonly List<LogEntry> _log = [];
    private long _currentTerm;
    private NodeId? _votedFor;
    private SnapshotMetadata? _snapshot;
    private byte[]? _snapshotData;
    private PersistedConfiguration? _configuration;
    private ImmutableSortedSet<NodeId>? _bootstrapLock;
    private bool _disposed;

    /// <inheritdoc/>
    /// <value>Always <see langword="false"/>.</value>
    public bool IsDurable => false;

    private long FirstLogIndex => (_snapshot?.LastIncludedIndex ?? 0) + 1;

    private long LastLogIndex => _log.Count > 0 ? _log[^1].Index : FirstLogIndex - 1;

    private long LastLogTerm => _log.Count > 0 ? _log[^1].Term : _snapshot?.LastIncludedTerm ?? 0;

    /// <inheritdoc/>
    public ValueTask<RaftStorageState> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            return ValueTask.FromResult(new RaftStorageState(
                _currentTerm,
                _votedFor,
                FirstLogIndex,
                LastLogIndex,
                LastLogTerm,
                _snapshot,
                _configuration,
                _bootstrapLock));
        }
    }

    /// <inheritdoc/>
    public ValueTask SaveTermAndVoteAsync(long term, NodeId? votedFor, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(term);
        if (votedFor == default(NodeId))
        {
            throw new ArgumentException("The all-zero node id is not valid.", nameof(votedFor));
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            if (term < _currentTerm)
            {
                throw new InvalidOperationException($"The term cannot go down from {_currentTerm} to {term}.");
            }

            if (term == _currentTerm && _votedFor is { } cast && votedFor != cast)
            {
                throw new InvalidOperationException($"The node already voted for {cast} in term {term}.");
            }

            _currentTerm = term;
            _votedFor = votedFor;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask AppendAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            var expectedIndex = LastLogIndex + 1;
            var minTerm = LastLogTerm;
            var copies = new LogEntry[entries.Count];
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

                copies[i] = new LogEntry(entry.Index, entry.Term, entry.Kind, entry.Timestamp, entry.Payload.ToArray());
                expectedIndex++;
                minTerm = entry.Term;
            }

            _log.AddRange(copies);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask TruncateFromAsync(long index, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfLessThan(index, FirstLogIndex);
            if (index <= LastLogIndex)
            {
                var start = (int)(index - FirstLogIndex);
                _log.RemoveRange(start, _log.Count - start);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<LogEntry>> ReadAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfLessThan(fromIndex, FirstLogIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(fromIndex, LastLogIndex + 1);
            var start = (int)(fromIndex - FirstLogIndex);
            var count = Math.Min(maxCount, _log.Count - start);
            IReadOnlyList<LogEntry> result = _log.GetRange(start, count);
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public async ValueTask SaveSnapshotAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            ThrowIfDisposed();
        }

        using var buffer = new MemoryStream();
        await data.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ThrowIfDisposed();
            if (_snapshot is { } current)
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

            // The entry at the snapshot's last index is either still in the log or is the stored
            // snapshot's last entry. If it matches, keep what follows; otherwise the log conflicts.
            var matchesSnapshot = metadata.LastIncludedIndex == _snapshot?.LastIncludedIndex;
            var keepFrom = matchesSnapshot ? 0 : _log.FindIndex(e => e.Index == metadata.LastIncludedIndex) + 1;
            if (matchesSnapshot || (keepFrom > 0 && _log[keepFrom - 1].Term == metadata.LastIncludedTerm))
            {
                _log.RemoveRange(0, keepFrom);
            }
            else
            {
                _log.Clear();
            }

            _snapshot = metadata;
            _snapshotData = bytes;
        }
    }

    /// <inheritdoc/>
    public ValueTask<Stream?> OpenSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            Stream? stream = _snapshotData is null ? null : new MemoryStream(_snapshotData, writable: false);
            return ValueTask.FromResult(stream);
        }
    }

    /// <inheritdoc/>
    public ValueTask SaveConfigurationAsync(PersistedConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            _configuration = configuration;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask SaveBootstrapLockAsync(ImmutableSortedSet<NodeId> lockedSet, CancellationToken cancellationToken = default)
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

        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_bootstrapLock is { } locked && !locked.SetEquals(lockedSet))
            {
                throw new InvalidOperationException("The node already locked a different bootstrap set.");
            }

            _bootstrapLock ??= lockedSet.WithComparer(null);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask WipeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfDisposed();
            _log.Clear();
            _currentTerm = 0;
            _votedFor = null;
            _snapshot = null;
            _snapshotData = null;
            _configuration = null;
            _bootstrapLock = null;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _log.Clear();
            _snapshotData = null;
        }

        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
