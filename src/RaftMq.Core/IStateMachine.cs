namespace RaftMq;

/// <summary>
/// The application's replicated state. The engine applies committed log entries to it in log
/// order, on every node, so every node ends up with the same state.
/// </summary>
/// <remarks>
/// <para>
/// The engine calls the methods one at a time, from its applier loop, never concurrently. The
/// applier runs apart from the engine's event loop, so a slow apply never delays elections or
/// heartbeats; it only delays the results of later proposals.
/// </para>
/// <para>
/// Applies must be deterministic: given the same state and entry, every node must reach the same
/// state and return the same result. An apply must either finish or have no effect. That covers an
/// apply that throws, and one cancelled because the node is stopping: the engine applies that
/// entry again on the next start.
/// </para>
/// </remarks>
public interface IStateMachine
{
    /// <summary>
    /// Applies a committed command to the state.
    /// </summary>
    /// <param name="entry">
    /// The entry to apply, of kind <see cref="LogEntryKind.Command"/>. Its payload is the command
    /// given to <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.
    /// </param>
    /// <param name="cancellationToken">Fires only when the node is stopping.</param>
    /// <returns>
    /// The result, which the node that proposed the command returns from
    /// <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>. Other nodes discard it.
    /// </returns>
    /// <remarks>
    /// An exception other than a cancellation on shutdown is the command's outcome: the node that
    /// proposed it throws it from <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>, and the entry counts as
    /// applied. It must leave the state unchanged and be thrown on every node alike, such as a
    /// <see cref="FormatException"/> for a malformed command.
    /// </remarks>
    ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the whole state to <paramref name="destination"/>, so that
    /// <see cref="RestoreSnapshotAsync"/> can rebuild it.
    /// </summary>
    /// <remarks>
    /// The engine calls it between two applies, once enough entries have been applied since the
    /// last snapshot, and then compacts its log. It is called on the applier loop, so later
    /// applies wait for it. An exception skips this snapshot; the engine tries again later.
    /// </remarks>
    /// <param name="destination">
    /// The stream to write the snapshot to, from its current position. The engine owns it: do not
    /// dispose or seek it.
    /// </param>
    /// <param name="cancellationToken">Fires only when the node is stopping.</param>
    /// <returns>A task that completes when the snapshot is written.</returns>
    ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the whole state with the snapshot in <paramref name="source"/>.
    /// </summary>
    /// <remarks>
    /// The engine calls it on start, if storage holds a snapshot, and when a node too far behind
    /// receives the leader's snapshot.
    /// </remarks>
    /// <param name="source">
    /// A stream holding, from its current position to its end, a snapshot that
    /// <see cref="CreateSnapshotAsync"/> wrote, possibly on another node. The engine owns it.
    /// </param>
    /// <param name="cancellationToken">Fires only when the node is stopping.</param>
    /// <returns>A task that completes when the state is restored.</returns>
    ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken);
}
