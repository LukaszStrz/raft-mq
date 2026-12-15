namespace RaftMq;

/// <summary>
/// One entry of a <see cref="RaftLogPage"/>, with the parts the engine adds to it decoded.
/// </summary>
public sealed class RaftLogPageEntry
{
    /// <summary>
    /// Creates a page entry.
    /// </summary>
    /// <param name="entry">The entry. For a command, its payload is the application's command alone.</param>
    /// <param name="proposalId">The id of the proposal that made a command entry, or <see langword="null"/>.</param>
    /// <param name="configuration">The configuration a configuration entry holds, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    public RaftLogPageEntry(LogEntry entry, ProposalId? proposalId, ClusterConfiguration? configuration)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Entry = entry;
        ProposalId = proposalId;
        Configuration = configuration;
    }

    /// <summary>
    /// Gets the entry. For a <see cref="LogEntryKind.Command"/> entry the payload is the
    /// application's command, as <see cref="IStateMachine.ApplyAsync"/> receives it; for the other
    /// kinds it is the engine's own encoding, which may change between versions.
    /// </summary>
    public LogEntry Entry { get; }

    /// <summary>
    /// Gets the id of the proposal that made a <see cref="LogEntryKind.Command"/> entry, or
    /// <see langword="null"/> for the other kinds.
    /// </summary>
    public ProposalId? ProposalId { get; }

    /// <summary>
    /// Gets the configuration a <see cref="LogEntryKind.Configuration"/> entry holds, or
    /// <see langword="null"/> for the other kinds. A node runs with the latest configuration in
    /// its log, committed or not.
    /// </summary>
    public ClusterConfiguration? Configuration { get; }
}
