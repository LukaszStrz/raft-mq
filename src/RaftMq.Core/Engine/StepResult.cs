using System.Collections.Immutable;
using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <summary>
/// What the node must do after one <see cref="RaftStateMachine.Step"/>.
/// </summary>
/// <remarks>
/// Durability barrier: when <see cref="Persist"/> or <see cref="Log"/> is set, the node writes them
/// (term and vote first), in order with every earlier write. A message leaves only once the writes
/// it depends on are durable: every message waits for the latest term-and-vote write, which it may
/// reveal, and an <see cref="AppendEntriesResult"/> also waits for the latest log write, whose
/// entries it may acknowledge. A leader's <see cref="AppendEntries"/> need not wait for its own log
/// write, because the leader counts its own log toward commit only up to the
/// <see cref="LogPersisted"/> the node steps after each log write. <see cref="RaftNode"/> applies
/// these rules.
/// </remarks>
internal sealed class StepResult
{
    /// <summary>
    /// Creates a step result.
    /// </summary>
    /// <param name="persist">The term and vote to persist, or <see langword="null"/> if they did not change.</param>
    /// <param name="messages">The messages to send, in order.</param>
    /// <param name="statusChanged">The new status if the role, term or leader changed, otherwise <see langword="null"/>.</param>
    /// <param name="log">The log change to persist, or <see langword="null"/> if the log did not change.</param>
    /// <param name="commitIndex">The new commit index if it advanced, otherwise <see langword="null"/>.</param>
    /// <param name="reads">The node's own reads that finished.</param>
    /// <param name="snapshotChunks">The snapshot chunks to read and send.</param>
    /// <param name="installSnapshot">A snapshot received from the leader, to store and restore.</param>
    /// <param name="removed">Whether the node was removed from the cluster in this step.</param>
    public StepResult(
        TermAndVote? persist,
        ImmutableArray<OutboundMessage> messages,
        RaftStatus? statusChanged,
        LogWrite? log = null,
        long? commitIndex = null,
        ImmutableArray<ReadResult> reads = default,
        ImmutableArray<SnapshotChunkRequest> snapshotChunks = default,
        SnapshotInstall? installSnapshot = null,
        bool removed = false)
    {
        Removed = removed;
        SnapshotChunks = snapshotChunks.IsDefault ? [] : snapshotChunks;
        InstallSnapshot = installSnapshot;
        Persist = persist;
        Messages = messages.IsDefault ? [] : messages;
        StatusChanged = statusChanged;
        Log = log;
        CommitIndex = commitIndex;
        Reads = reads.IsDefault ? [] : reads;
    }

    /// <summary>
    /// Gets the result of a step that changed nothing.
    /// </summary>
    public static StepResult None { get; } = new(null, [], null);

    /// <summary>
    /// Gets the term and vote to persist before <see cref="Messages"/> are sent, or
    /// <see langword="null"/> if they did not change.
    /// </summary>
    public TermAndVote? Persist { get; }

    /// <summary>
    /// Gets the messages to send, in order.
    /// </summary>
    public ImmutableArray<OutboundMessage> Messages { get; }

    /// <summary>
    /// Gets the node's new status if its role, term or known leader changed in this step, otherwise
    /// <see langword="null"/>.
    /// </summary>
    public RaftStatus? StatusChanged { get; }

    /// <summary>
    /// Gets the log change to persist, or
    /// <see langword="null"/> if the log did not change.
    /// </summary>
    public LogWrite? Log { get; }

    /// <summary>
    /// Gets the new commit index if it advanced in this step, otherwise <see langword="null"/>.
    /// Entries up to it may be applied; the commit index itself is not persisted.
    /// </summary>
    public long? CommitIndex { get; }

    /// <summary>
    /// Gets the node's own reads (<see cref="ReadRequest"/>) that finished in this step. A read
    /// index is confirmed when it is returned: it reveals no term or vote, so it need not wait for
    /// a storage write.
    /// </summary>
    public ImmutableArray<ReadResult> Reads { get; }

    /// <summary>
    /// Gets the snapshot chunks the leader sends: the node reads each from its stored snapshot and
    /// sends it as an <see cref="Messages.InstallSnapshot"/>, under the same barrier as any message.
    /// If the stored snapshot is no longer the one requested, the node skips the chunk, and the
    /// leader asks for it again after a heartbeat round without an answer.
    /// </summary>
    public ImmutableArray<SnapshotChunkRequest> SnapshotChunks { get; }

    /// <summary>
    /// Gets a snapshot received from the leader, or <see langword="null"/>. The node stores it
    /// before the step's log write, in the same storage write, and hands it to the applier before
    /// any entry after it. The log already reflects it: the entries it covers are gone, and the
    /// commit index is at least its last index.
    /// </summary>
    public SnapshotInstall? InstallSnapshot { get; }

    /// <summary>
    /// Gets whether the node was removed from the cluster in this step (see
    /// <see cref="RaftStateMachine.IsRemoved"/>). The node stops and wipes its storage; the result
    /// carries no messages.
    /// </summary>
    public bool Removed { get; }

    /// <summary>
    /// Gets whether the step changed nothing.
    /// </summary>
    public bool IsEmpty => Persist is null && Messages.IsEmpty && StatusChanged is null && Log is null && CommitIndex is null && Reads.IsEmpty
        && SnapshotChunks.IsEmpty && InstallSnapshot is null && !Removed;
}

/// <summary>
/// The outcome of a <see cref="ReadRequest"/>.
/// </summary>
/// <param name="RequestId">The read's id.</param>
/// <param name="Index">
/// The read index: once the node has applied up to it, its state reflects every write committed
/// before the read. <see langword="null"/> if the read failed because no leader confirmed it; the
/// caller may try again.
/// </param>
internal readonly record struct ReadResult(Guid RequestId, long? Index);

/// <summary>
/// A change to the stored log: remove the entries from <see cref="TruncateFrom"/> on (if set), then
/// append <see cref="Entries"/>.
/// </summary>
/// <param name="TruncateFrom">The first index to remove, or <see langword="null"/> to remove nothing.</param>
/// <param name="Entries">The entries to append after the truncation, in index order.</param>
internal sealed record LogWrite(long? TruncateFrom, ImmutableArray<LogEntry> Entries);

/// <summary>
/// A request to send one chunk of the stored snapshot to a follower.
/// </summary>
/// <param name="To">The follower.</param>
/// <param name="Term">The leader's term, for the envelope.</param>
/// <param name="Snapshot">The snapshot the leader is sending.</param>
/// <param name="Offset">The byte offset of the chunk.</param>
internal readonly record struct SnapshotChunkRequest(NodeId To, long Term, SnapshotMetadata Snapshot, long Offset);

/// <summary>
/// A whole snapshot a follower received from the leader, in the engine's layout
/// (<see cref="SnapshotFormat"/>).
/// </summary>
/// <param name="Metadata">What the snapshot covers.</param>
/// <param name="Data">The snapshot's bytes.</param>
internal sealed record SnapshotInstall(SnapshotMetadata Metadata, ReadOnlyMemory<byte> Data);

/// <summary>
/// A message to send to one node. The node wraps it in an <see cref="Envelope"/>.
/// </summary>
/// <param name="To">The recipient.</param>
/// <param name="Term">The sender's term, for the envelope.</param>
/// <param name="Body">The message body.</param>
internal readonly record struct OutboundMessage(NodeId To, long Term, MessageBody Body);

/// <summary>
/// The durable Raft state that changes on elections.
/// </summary>
/// <param name="Term">The current term.</param>
/// <param name="VotedFor">The node voted for in <paramref name="Term"/>, or <see langword="null"/>.</param>
internal readonly record struct TermAndVote(long Term, NodeId? VotedFor);

/// <summary>
/// The node's role, term and known leader.
/// </summary>
/// <param name="Role">The node's role.</param>
/// <param name="Term">The node's current term.</param>
/// <param name="Leader">The leader of <paramref name="Term"/> if known, otherwise <see langword="null"/>.</param>
internal readonly record struct RaftStatus(RaftRole Role, long Term, NodeId? Leader);
