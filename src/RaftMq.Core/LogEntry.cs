namespace RaftMq;

/// <summary>
/// An entry in the replicated Raft log.
/// </summary>
public sealed class LogEntry
{
    /// <summary>
    /// Creates a log entry.
    /// </summary>
    /// <param name="index">The entry's position in the log, starting at 1.</param>
    /// <param name="term">The leader term in which the entry was appended, starting at 1.</param>
    /// <param name="kind">What the entry holds.</param>
    /// <param name="timestamp">The leader's clock when it appended the entry.</param>
    /// <param name="payload">The entry's content, opaque to the log.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="index"/> or <paramref name="term"/> is less than 1, or <paramref name="kind"/>
    /// is not a defined value.
    /// </exception>
    public LogEntry(long index, long term, LogEntryKind kind, DateTimeOffset timestamp, ReadOnlyMemory<byte> payload)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(term, 1);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown log entry kind.");
        }

        Index = index;
        Term = term;
        Kind = kind;
        Timestamp = timestamp;
        Payload = payload;
    }

    /// <summary>
    /// Gets the entry's position in the log, starting at 1.
    /// </summary>
    public long Index { get; }

    /// <summary>
    /// Gets the leader term in which the entry was appended.
    /// </summary>
    public long Term { get; }

    /// <summary>
    /// Gets what the entry holds.
    /// </summary>
    public LogEntryKind Kind { get; }

    /// <summary>
    /// Gets the leader's clock when it appended the entry. The leader never stamps an entry earlier
    /// than the entry before it, so stamps never go backwards along the log.
    /// </summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>
    /// Gets the entry's content. In the log, a <see cref="LogEntryKind.Command"/> entry holds the
    /// engine's session header (the proposal id and client floor) followed by the application's
    /// command; the entry <see cref="IStateMachine.ApplyAsync"/> receives holds the command alone,
    /// which the engine treats as opaque bytes.
    /// </summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Kind} #{Index} (term {Term}, {Payload.Length} bytes)";
}
