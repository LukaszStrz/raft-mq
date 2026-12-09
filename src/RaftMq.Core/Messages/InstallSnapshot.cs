namespace RaftMq.Messages;

/// <summary>
/// The leader sends one chunk of a snapshot to a node that is too far behind for log entries. The
/// leader is the envelope's sender and its term is the envelope's term.
/// </summary>
/// <param name="LastIncludedIndex">The index of the last entry the snapshot replaces.</param>
/// <param name="LastIncludedTerm">The term of the entry at <paramref name="LastIncludedIndex"/>.</param>
/// <param name="Configuration">The cluster configuration as of <paramref name="LastIncludedIndex"/>.</param>
/// <param name="Offset">The byte offset of <paramref name="Data"/> in the snapshot.</param>
/// <param name="Data">The chunk's bytes.</param>
/// <param name="Done">Whether this is the last chunk.</param>
public sealed record InstallSnapshot(
    long LastIncludedIndex,
    long LastIncludedTerm,
    ClusterConfiguration Configuration,
    long Offset,
    ReadOnlyMemory<byte> Data,
    bool Done) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.InstallSnapshot;
}

/// <summary>
/// The answer to an <see cref="InstallSnapshot"/> chunk. The envelope's term is the receiver's
/// current term.
/// </summary>
/// <param name="LastIncludedIndex">The snapshot the answer is about.</param>
/// <param name="NextOffset">
/// The byte offset the receiver expects next. The leader resends from there if a chunk was lost.
/// </param>
/// <param name="Done">Whether the receiver has the whole snapshot and installed it.</param>
public sealed record InstallSnapshotResult(long LastIncludedIndex, long NextOffset, bool Done) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.InstallSnapshotResult;
}
