using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Monitoring;

/// <summary>A node the passive observer heard on the control channel, as of its latest heartbeat.</summary>
internal sealed record HeardNode(
    NodeId Id,
    string Incarnation,
    long Term,
    bool IsLeader,
    DateTimeOffset LastSeen,
    Uri? ControlUrl);

/// <summary>One poll of one control endpoint: its status and key/values, or why it failed.</summary>
internal sealed record PolledNode(
    Uri ControlUrl,
    NodeStatusReport? Status,
    IReadOnlyDictionary<string, string>? Items,
    string? Error);

/// <summary>Everything the monitor learned in one round: what it heard, what it polled, and the processes.</summary>
internal sealed record ClusterSample(
    DateTimeOffset At,
    IReadOnlyList<HeardNode> Heard,
    IReadOnlyList<PolledNode> Polled,
    IReadOnlyList<NodeProcessInfo> Processes);

/// <summary>A node's place in the cluster's configuration, as the dashboard sees it.</summary>
internal enum MemberState
{
    /// <summary>Not in the configuration: still discovering, not added yet, or removed.</summary>
    NotMember,

    /// <summary>A non-voting member that receives the log.</summary>
    Learner,

    /// <summary>A voting member that the dashboard hears.</summary>
    Voter,

    /// <summary>A voting member the dashboard has not heard for a while: killed, paused or cut off.</summary>
    Stale,
}

/// <summary>One row of the node table.</summary>
internal sealed record NodeRow(
    NodeId Id,
    string Name,
    NodeProcessInfo? Process,
    string Role,
    long? Term,
    NodeId? LeaderId,
    long? CommitIndex,
    long? AppliedIndex,
    DateTimeOffset? LastHeard,
    MemberState Member,
    Uri? ControlUrl,
    bool IsDegraded,
    string? PollError,
    IReadOnlyDictionary<string, string>? Items)
{
    /// <summary>Whether the dashboard can send this node key/value writes.</summary>
    public bool CanWrite => ControlUrl is not null && PollError is null && (Process is null || Process.IsAlive);
}

/// <summary>What kind of thing an event says happened.</summary>
internal enum ClusterEventKind
{
    Process,
    Election,
    Membership,
    Liveness,
}

/// <summary>One line of the event log.</summary>
internal sealed record ClusterEvent(DateTimeOffset At, ClusterEventKind Kind, string Text);

/// <summary>One point of the membership timeline: the configuration from <see cref="At"/> on.</summary>
internal sealed record MembershipEntry(
    DateTimeOffset At,
    long Term,
    IReadOnlyList<string> Voters,
    IReadOnlyList<string> Learners,
    string Change);

/// <summary>The dashboard's whole picture of the cluster after one monitor round.</summary>
internal sealed record ClusterView(
    DateTimeOffset At,
    long Term,
    NodeId? LeaderId,
    string? LeaderName,
    IReadOnlyList<NodeRow> Nodes,
    IReadOnlyList<string> Keys,
    IReadOnlyList<ClusterEvent> Events,
    IReadOnlyList<MembershipEntry> Timeline)
{
    public static ClusterView Empty { get; } = new(DateTimeOffset.MinValue, 0, null, null, [], [], [], []);
}
