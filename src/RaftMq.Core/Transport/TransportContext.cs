namespace RaftMq.Transport;

/// <summary>
/// What a transport needs to know to start: the cluster, the local node and where to deliver
/// received messages.
/// </summary>
/// <param name="ClusterName">The cluster whose traffic the transport carries.</param>
/// <param name="Self">The local node's id.</param>
/// <param name="OnMessage">
/// Called for every received message. It may be called concurrently from any thread. The engine
/// only enqueues the message and returns, so the callback never blocks.
/// </param>
public sealed record TransportContext(
    string ClusterName,
    NodeId Self,
    Func<InboundMessage, ValueTask> OnMessage);
