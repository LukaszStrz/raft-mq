using System.Collections.Immutable;

namespace RaftMq.Storage;

/// <summary>
/// Persists the state a Raft node must not forget across a restart: the current term and vote, the
/// log, the latest snapshot, the cluster configuration the node runs with and its bootstrap lock.
/// </summary>
/// <remarks>
/// <para>Every implementation must follow these rules, which the shared storage contract tests check:</para>
/// <list type="bullet">
/// <item><description>A write is complete, and durable if <see cref="IsDurable"/> is <see langword="true"/>,
/// when its task completes. The engine sends no message that depends on a write before that.</description></item>
/// <item><description>The term never goes down, and the vote never changes within a term once it is cast.
/// A write that would break this throws <see cref="InvalidOperationException"/> and changes nothing.</description></item>
/// <item><description>The log is contiguous: entries are appended right after the last one, and only
/// entries after the snapshot can be truncated. Invalid arguments throw and change nothing.</description></item>
/// <item><description>A node locks at most one bootstrap set. Only <see cref="WipeAsync"/> clears the lock,
/// together with everything else.</description></item>
/// <item><description>Calls may come from several threads. The engine writes from one storage writer at a
/// time, but the applier and replication read concurrently with it.</description></item>
/// <item><description>After <see cref="IAsyncDisposable.DisposeAsync"/>, every other call throws
/// <see cref="ObjectDisposedException"/>.</description></item>
/// </list>
/// </remarks>
public interface IRaftStorage : IAsyncDisposable
{
    /// <summary>
    /// Gets whether the stored state survives a process restart. When it is <see langword="false"/>,
    /// a node restarted under the same id may vote twice in one term or lose entries it
    /// acknowledged, which can break Raft safety; give such a node a new id on every start.
    /// </summary>
    bool IsDurable { get; }

    /// <summary>
    /// Reads the stored state, other than log entries and snapshot data. A node calls it once at
    /// startup and then tracks the state itself.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The stored state.</returns>
    ValueTask<RaftStorageState> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the current term and the node voted for in it.
    /// </summary>
    /// <param name="term">The current term, 0 or more and never lower than the stored term.</param>
    /// <param name="votedFor">
    /// The node voted for in <paramref name="term"/>, or <see langword="null"/> if none. In the same
    /// term a vote can be cast once, and then only stored again unchanged.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the write is stored.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="term"/> is negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="votedFor"/> is the all-zero id.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="term"/> is lower than the stored term, or the vote in the stored term would change.
    /// </exception>
    ValueTask SaveTermAndVoteAsync(long term, NodeId? votedFor, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends entries to the end of the log.
    /// </summary>
    /// <param name="entries">
    /// The entries, with consecutive indexes starting right after the last entry (or the snapshot if the
    /// log is empty), and terms that never go down, starting at or above the last entry's term.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the entries are stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> or one of them is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The entries do not continue the log.</exception>
    ValueTask AppendAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the entry at <paramref name="index"/> and every entry after it, as a follower does when its
    /// log conflicts with the leader's. Nothing happens if the log ends before <paramref name="index"/>.
    /// </summary>
    /// <param name="index">The first index to remove, after the snapshot.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the removal is stored.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="index"/> is not after the snapshot (or is less than 1 without one).
    /// </exception>
    ValueTask TruncateFromAsync(long index, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads up to <paramref name="maxCount"/> consecutive entries starting at <paramref name="fromIndex"/>.
    /// </summary>
    /// <param name="fromIndex">
    /// The first index to read, from <see cref="RaftStorageState.FirstLogIndex"/> up to one past
    /// <see cref="RaftStorageState.LastLogIndex"/>. One past the end returns no entries.
    /// </param>
    /// <param name="maxCount">The most entries to return, 1 or more.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The entries, in index order. Fewer than <paramref name="maxCount"/> only at the end of the log.
    /// Callers must not change the returned list or the entries' payloads.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="fromIndex"/> is outside the log (for example, compacted into the snapshot), or
    /// <paramref name="maxCount"/> is less than 1.
    /// </exception>
    ValueTask<IReadOnlyList<LogEntry>> ReadAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a snapshot, replacing the previous one, and compacts the log. If the log holds the entry
    /// the snapshot ends at, with the same term, the entries after it are kept; otherwise the whole log
    /// is discarded.
    /// </summary>
    /// <param name="metadata">
    /// What the snapshot covers. Its <see cref="SnapshotMetadata.LastIncludedIndex"/> is not lower than
    /// the stored snapshot's, and if it is the same, so is its <see cref="SnapshotMetadata.LastIncludedTerm"/>.
    /// Replacing a snapshot at the same index keeps the log after it.
    /// </param>
    /// <param name="data">The snapshot's bytes, read from the current position to the end. The caller keeps ownership.</param>
    /// <param name="cancellationToken">Cancels the write. A cancelled write leaves the previous snapshot in place.</param>
    /// <returns>A task that completes when the snapshot is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="metadata"/> or <paramref name="data"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The snapshot is older than the stored one, or ends at the same index in another term.
    /// </exception>
    ValueTask SaveSnapshotAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the stored snapshot's bytes for reading. Every call returns a new stream, which the caller
    /// disposes, and a later snapshot does not change a stream that is already open.
    /// </summary>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>A readable stream positioned at the start, or <see langword="null"/> if there is no snapshot.</returns>
    ValueTask<Stream?> OpenSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the cluster configuration the node runs with and its incarnation, replacing any stored
    /// one. A node that finds one at startup resumes instead of bootstrapping.
    /// </summary>
    /// <param name="configuration">The configuration to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the configuration is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    ValueTask SaveConfigurationAsync(PersistedConfiguration configuration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the bootstrap set this node locked. A node locks at most one set, ever: storing the same
    /// set again does nothing, and storing a different one throws.
    /// </summary>
    /// <param name="lockedSet">The locked set, not empty.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the lock is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lockedSet"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="lockedSet"/> is empty or holds the all-zero id.</exception>
    /// <exception cref="InvalidOperationException">A different set is already locked.</exception>
    ValueTask SaveBootstrapLockAsync(ImmutableSortedSet<NodeId> lockedSet, CancellationToken cancellationToken = default);

    /// <summary>
    /// Erases everything: term, vote, log, snapshot, configuration and bootstrap lock. A node does this
    /// when it gives up its identity and continues under a new node id.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wipe.</param>
    /// <returns>A task that completes when the storage is empty.</returns>
    ValueTask WipeAsync(CancellationToken cancellationToken = default);
}
