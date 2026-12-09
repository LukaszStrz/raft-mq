namespace RaftMq.Transport;

/// <summary>
/// Carries raft-mq messages between the nodes of a cluster over a message broker. This is the only
/// interface a broker plugin implements.
/// </summary>
/// <remarks>
/// <para>Every plugin must follow these rules, which the shared conformance suite checks:</para>
/// <list type="bullet">
/// <item><description>A message sent to a node is delivered only to that node. A broadcast reaches every
/// live node of the same cluster, the sender included (the engine filters itself out).</description></item>
/// <item><description>Clusters with different <see cref="TransportContext.ClusterName"/> values on the same
/// broker never see each other's traffic.</description></item>
/// <item><description>Losing, duplicating or delaying a message is allowed. Delivering it to the wrong node
/// or the wrong cluster is not.</description></item>
/// <item><description><see cref="SendAsync"/> and <see cref="BroadcastAsync"/> never block on the remote side.
/// Back-pressure surfaces as a dropped message and a metric, not as an exception.</description></item>
/// <item><description>The plugin retries a broker disconnect with backoff. The engine sees it only as silence
/// and <see cref="State"/> changes.</description></item>
/// <item><description><see cref="TransportContext.OnMessage"/> may be called concurrently from any thread.
/// The plugin must not rely on it for back-pressure.</description></item>
/// <item><description>Only one process per node id receives traffic: a second <see cref="StartAsync"/> for a
/// node id that is already live must fail.</description></item>
/// </list>
/// </remarks>
public interface ITransport : IAsyncDisposable
{
    /// <summary>
    /// Gets the largest payload, in bytes, that the broker accepts. The engine's own batch and chunk
    /// limits must fit under it.
    /// </summary>
    int MaxMessageSize { get; }

    /// <summary>
    /// Gets the connection state, for health checks and metrics. It is
    /// <see cref="TransportState.NotStarted"/> until <see cref="StartAsync"/> is called.
    /// </summary>
    TransportState State { get; }

    /// <summary>
    /// Raised after <see cref="State"/> has changed, with the new state. It may be raised on any thread.
    /// </summary>
    /// <remarks>
    /// Handlers must return quickly and must not throw. The plugin must not let a slow or throwing
    /// handler stall its reconnect loop or its message delivery: it raises the event outside that
    /// loop, or catches and logs handler exceptions.
    /// </remarks>
    event EventHandler<TransportState>? StateChanged;

    /// <summary>
    /// Starts receiving the messages addressed to <see cref="TransportContext.Self"/> and the
    /// broadcasts of <see cref="TransportContext.ClusterName"/>.
    /// </summary>
    /// <param name="context">The cluster, the local node and the callback for received messages.</param>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>A task that completes once the transport receives messages.</returns>
    /// <exception cref="InvalidOperationException">
    /// Another live process already receives traffic for the same node id.
    /// </exception>
    Task StartAsync(TransportContext context, CancellationToken ct);

    /// <summary>
    /// Sends a payload to one node. Used for Raft RPCs and their responses.
    /// </summary>
    /// <param name="recipient">The node to deliver the payload to.</param>
    /// <param name="payload">The serialized envelope.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <returns>A task that completes once the payload is handed to the broker or dropped.</returns>
    ValueTask SendAsync(NodeId recipient, ReadOnlyMemory<byte> payload, CancellationToken ct);

    /// <summary>
    /// Sends a payload to every live node of the cluster, the sender included. Used for discovery
    /// announcements and heartbeats.
    /// </summary>
    /// <param name="payload">The serialized envelope.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <returns>A task that completes once the payload is handed to the broker or dropped.</returns>
    ValueTask BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken ct);
}
