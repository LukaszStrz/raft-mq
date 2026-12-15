using RaftMq.Samples.Dashboard.Monitoring;

namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>Calls a node's control endpoint. Each call throws when the node answers with an error.</summary>
internal interface INodeControlClient
{
    /// <summary><c>POST /leave</c>: the node leaves the cluster, then exits.</summary>
    Task LeaveAsync(Uri controlUrl, CancellationToken ct);

    /// <summary><c>POST /network/pause</c> or <c>/network/resume</c>.</summary>
    Task SetNetworkPausedAsync(Uri controlUrl, bool paused, CancellationToken ct);

    /// <summary><c>GET /status</c>: the node's role, term, leader, configuration and indexes.</summary>
    Task<NodeStatusReport> GetStatusAsync(Uri controlUrl, CancellationToken ct);

    /// <summary><c>GET /kv</c>: every key and value the node has applied.</summary>
    Task<IReadOnlyDictionary<string, string>> GetItemsAsync(Uri controlUrl, CancellationToken ct);

    /// <summary>
    /// <c>GET /log</c>: a page of the node's own Raft log, from <paramref name="from"/> or, when it
    /// is <see langword="null"/>, the newest <paramref name="limit"/> entries.
    /// </summary>
    Task<NodeLogReport> GetLogAsync(Uri controlUrl, long? from, int limit, CancellationToken ct);

    /// <summary>
    /// <c>PUT /kv/{key}</c>, or <c>DELETE /kv/{key}</c> when <paramref name="value"/> is
    /// <see langword="null"/>, through Raft. Returns the key's previous value.
    /// </summary>
    Task<string?> WriteAsync(Uri controlUrl, string key, string? value, CancellationToken ct);
}
