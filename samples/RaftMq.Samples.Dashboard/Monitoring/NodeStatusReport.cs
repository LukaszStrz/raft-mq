using System.Text.Json;
using System.Text.Json.Serialization;

namespace RaftMq.Samples.Dashboard.Monitoring;

/// <summary>A node's <c>GET /status</c> answer, as the sample node writes it.</summary>
internal sealed record NodeStatusReport(
    string Id,
    string Role,
    long Term,
    string? LeaderId,
    string[] Voters,
    string[] Learners,
    long LastLogIndex,
    long CommitIndex,
    long AppliedIndex,
    bool IsDegraded,
    string[] SplitBootstrapIncarnations,
    bool NetworkPaused);

/// <summary>A key/value write's answer: the value the key had before.</summary>
internal sealed record WriteReport(string Key, string? Previous);

/// <summary>A node's <c>GET /log</c> answer: a page of its own Raft log, oldest entry first.</summary>
internal sealed record NodeLogReport(
    string Id,
    long SnapshotIndex,
    long SnapshotTerm,
    long LastIndex,
    long CommitIndex,
    long AppliedIndex,
    LogEntryReport[] Entries);

/// <summary>One entry of a <see cref="NodeLogReport"/>, as the sample node describes it.</summary>
internal sealed record LogEntryReport(
    long Index,
    long Term,
    string Kind,
    DateTimeOffset Timestamp,
    int PayloadBytes,
    string? Proposal = null,
    string? Operation = null,
    string? Key = null,
    string? Value = null,
    int? ValueBytes = null,
    bool Truncated = false,
    string[]? Voters = null,
    string[]? Learners = null,
    int? Tombstones = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(NodeStatusReport))]
[JsonSerializable(typeof(WriteReport))]
[JsonSerializable(typeof(NodeLogReport))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class MonitorJsonContext : JsonSerializerContext;
