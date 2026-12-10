using System.Collections.Immutable;

namespace RaftMq.Messages;

/// <summary>
/// The leader replicates log entries to a follower or learner; with no entries it is a heartbeat.
/// The leader is the envelope's sender and its term is the envelope's term.
/// </summary>
/// <param name="PrevLogIndex">The index of the entry just before <paramref name="Entries"/>, or 0 for the start of the log.</param>
/// <param name="PrevLogTerm">The term of the entry at <paramref name="PrevLogIndex"/>, or 0 for the start of the log.</param>
/// <param name="Entries">
/// The entries to append, in index order. Empty for a heartbeat. A <c>default</c> array is stored as
/// empty, so a body decoded without the field never throws on use.
/// </param>
/// <param name="LeaderCommit">The leader's commit index.</param>
public sealed record AppendEntries(
    long PrevLogIndex,
    long PrevLogTerm,
    ImmutableArray<LogEntry> Entries,
    long LeaderCommit) : MessageBody
{
    private readonly ImmutableArray<LogEntry> entries = Normalize(Entries);

    /// <summary>
    /// Gets the entries to append, in index order. Never a <c>default</c> array.
    /// </summary>
    public ImmutableArray<LogEntry> Entries
    {
        get => entries;
        init => entries = Normalize(value);
    }

    /// <summary>
    /// Gets the leader's read round when it sent this request: the follower echoes it in its
    /// <see cref="AppendEntriesResult.ReadRound"/>. A leader confirms a read index once a majority
    /// of voters echoed a round it started after the read arrived. 0 when no read was ever started.
    /// </summary>
    public long ReadRound { get; init; }

    /// <inheritdoc/>
    public override MessageType Type => MessageType.AppendEntries;

    private static ImmutableArray<LogEntry> Normalize(ImmutableArray<LogEntry> value) =>
        value.IsDefault ? [] : value;
}

/// <summary>
/// The answer to an <see cref="AppendEntries"/>. The envelope's term is the receiver's current term.
/// </summary>
/// <param name="Success">Whether the receiver's log matched at the previous index and the entries were appended.</param>
/// <param name="MatchIndex">
/// On success, the index of the last entry the receiver's log now holds from this request. The
/// leader uses it instead of its own bookkeeping, because results may arrive reordered or twice.
/// </param>
/// <param name="ConflictIndex">
/// On failure, the index the leader should retry from: the first index of the conflicting term, or
/// the receiver's last index plus one if its log is too short.
/// </param>
/// <param name="ConflictTerm">On failure, the term of the conflicting entry, or 0 if the receiver's log is too short.</param>
public sealed record AppendEntriesResult(bool Success, long MatchIndex, long ConflictIndex, long ConflictTerm) : MessageBody
{
    /// <summary>
    /// Gets the <see cref="AppendEntries.ReadRound"/> of the request this answers, or 0 when it
    /// answers a request of an older term.
    /// </summary>
    public long ReadRound { get; init; }

    /// <inheritdoc/>
    public override MessageType Type => MessageType.AppendEntriesResult;
}
