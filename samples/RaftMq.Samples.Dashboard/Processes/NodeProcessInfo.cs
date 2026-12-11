namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>The life cycle of a node process the dashboard started.</summary>
internal enum NodeProcessState
{
    /// <summary>The process runs.</summary>
    Running,

    /// <summary>A graceful stop asked the node to leave; the process runs until the leave completes.</summary>
    Stopping,

    /// <summary>The process exited on its own, after a graceful stop or a failure.</summary>
    Exited,

    /// <summary>The dashboard killed the process.</summary>
    Killed,
}

/// <summary>A snapshot of one node process the dashboard started.</summary>
internal sealed record NodeProcessInfo(
    string Name,
    NodeId NodeId,
    int ProcessId,
    Uri ControlUrl,
    NodeProcessState State,
    bool NetworkPaused,
    DateTimeOffset StartedAt,
    DateTimeOffset? ExitedAt,
    int? ExitCode,
    string? LastError,
    IReadOnlyList<string> RecentOutput)
{
    /// <summary>Whether the process still runs.</summary>
    public bool IsAlive => State is NodeProcessState.Running or NodeProcessState.Stopping;
}
