namespace RaftMq;

/// <summary>
/// What a <see cref="LogEntry"/> holds.
/// </summary>
public enum LogEntryKind
{
    /// <summary>An application command, passed to the state machine.</summary>
    Command = 0,

    /// <summary>A new cluster configuration (voters, learners and tombstones).</summary>
    Configuration = 1,

    /// <summary>An empty entry a new leader appends to commit entries from earlier terms.</summary>
    NoOp = 2,

    /// <summary>Client session housekeeping for exactly-once apply.</summary>
    Session = 3,

    /// <summary>A decision to dissolve this cluster after a split bootstrap.</summary>
    Dissolve = 4,
}
