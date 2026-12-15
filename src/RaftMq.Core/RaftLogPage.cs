namespace RaftMq;

/// <summary>
/// A run of entries from a node's own log, from <see cref="IRaftNode.ReadLogAsync"/>, with the
/// bounds of the log at the time of the read. It shows what this node holds, which can differ from
/// other nodes until they catch up.
/// </summary>
public sealed class RaftLogPage
{
    /// <summary>
    /// Creates a page.
    /// </summary>
    /// <param name="snapshotIndex">The last index compacted into the node's snapshot, or 0 if there is none.</param>
    /// <param name="snapshotTerm">The term of the entry at <paramref name="snapshotIndex"/>, or 0 if there is no snapshot.</param>
    /// <param name="lastIndex">The index of the last entry in the node's log.</param>
    /// <param name="commitIndex">The highest index the node knows to be committed.</param>
    /// <param name="entries">The entries, in index order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    public RaftLogPage(long snapshotIndex, long snapshotTerm, long lastIndex, long commitIndex, IReadOnlyList<RaftLogPageEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        SnapshotIndex = snapshotIndex;
        SnapshotTerm = snapshotTerm;
        LastIndex = lastIndex;
        CommitIndex = commitIndex;
        Entries = entries;
    }

    /// <summary>
    /// Gets the last index compacted into the node's snapshot, or 0 if there is none. The node no
    /// longer holds the entries up to it, only the state they produced.
    /// </summary>
    public long SnapshotIndex { get; }

    /// <summary>
    /// Gets the term of the entry at <see cref="SnapshotIndex"/>, or 0 if there is no snapshot.
    /// </summary>
    public long SnapshotTerm { get; }

    /// <summary>
    /// Gets the index of the last entry in the node's log, or <see cref="SnapshotIndex"/> if the
    /// log after the snapshot is empty. It can include entries not yet written to storage.
    /// </summary>
    public long LastIndex { get; }

    /// <summary>
    /// Gets the highest index the node knows to be committed.
    /// </summary>
    public long CommitIndex { get; }

    /// <summary>
    /// Gets the entries that were read, in index order.
    /// </summary>
    public IReadOnlyList<RaftLogPageEntry> Entries { get; }
}
