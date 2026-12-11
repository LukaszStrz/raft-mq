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

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(NodeStatusReport))]
[JsonSerializable(typeof(WriteReport))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class MonitorJsonContext : JsonSerializerContext;
