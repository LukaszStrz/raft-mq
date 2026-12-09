using System.Collections.Immutable;

namespace RaftMq.Storage;

/// <summary>
/// The state an <see cref="IRaftStorage"/> holds, other than log entries and snapshot data, as
/// <see cref="IRaftStorage.LoadAsync"/> returns it.
/// </summary>
/// <remarks>
/// Record equality compares <see cref="BootstrapLock"/> by reference. Use
/// <see cref="ImmutableSortedSet{T}.SetEquals"/> to compare locked sets.
/// </remarks>
/// <param name="CurrentTerm">The current term, 0 before the first one.</param>
/// <param name="VotedFor">The node voted for in <paramref name="CurrentTerm"/>, or <see langword="null"/> if none.</param>
/// <param name="FirstLogIndex">
/// The index of the first entry in the log: 1, or one past the snapshot. The log is empty when it is
/// greater than <paramref name="LastLogIndex"/>.
/// </param>
/// <param name="LastLogIndex">The index of the last entry, or of the snapshot's last entry if the log is empty, or 0.</param>
/// <param name="LastLogTerm">The term of the entry at <paramref name="LastLogIndex"/>, or 0.</param>
/// <param name="Snapshot">What the stored snapshot covers, or <see langword="null"/> if there is none.</param>
/// <param name="Configuration">The stored cluster configuration, or <see langword="null"/> if there is none.</param>
/// <param name="BootstrapLock">The bootstrap set this node locked, or <see langword="null"/> if none.</param>
public sealed record RaftStorageState(
    long CurrentTerm,
    NodeId? VotedFor,
    long FirstLogIndex,
    long LastLogIndex,
    long LastLogTerm,
    SnapshotMetadata? Snapshot,
    PersistedConfiguration? Configuration,
    ImmutableSortedSet<NodeId>? BootstrapLock);
