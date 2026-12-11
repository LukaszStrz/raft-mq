namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>Calls a node's control endpoint. Each call throws when the node answers with an error.</summary>
internal interface INodeControlClient
{
    /// <summary><c>POST /leave</c>: the node leaves the cluster, then exits.</summary>
    Task LeaveAsync(Uri controlUrl, CancellationToken ct);

    /// <summary><c>POST /network/pause</c> or <c>/network/resume</c>.</summary>
    Task SetNetworkPausedAsync(Uri controlUrl, bool paused, CancellationToken ct);
}
