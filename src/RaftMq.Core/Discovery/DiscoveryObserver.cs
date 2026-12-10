using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Transport;

namespace RaftMq.Discovery;

/// <summary>
/// Watches a cluster's control channel without joining it, for dashboards and tools: it receives
/// every node's <see cref="Announce"/> and <see cref="Heartbeat"/> and keeps a table of the nodes
/// it heard, but never sends anything, so no node ever sees it and it is never counted as a node.
/// </summary>
/// <remarks>
/// The observer listens under a new <see cref="NodeId"/> of its own, which the transport needs to
/// deliver broadcasts. It owns the transport it was given and disposes it when it is disposed, or
/// when it fails to start. A node sends its <see cref="Announce"/> when it starts and again when it
/// hears a node it did not know, so an observer started after the nodes learns their ids, terms and
/// leaders from the next heartbeat, but their version and metadata only once some node starts.
/// </remarks>
public sealed class DiscoveryObserver : IAsyncDisposable
{
    private readonly ITransport _transport;
    private readonly InboundEnvelopeFilter _filter;
    private readonly DiscoveryTable _table;
    private int _disposed;

    private DiscoveryObserver(string clusterName, ITransport transport, TimeProvider time, ILoggerFactory loggerFactory)
    {
        ClusterName = clusterName;
        _transport = transport;
        _filter = new InboundEnvelopeFilter(
            clusterName,
            ProtocolVersion.Current,
            JsonMessageSerializer.Default,
            loggerFactory.CreateLogger<InboundEnvelopeFilter>());
        _table = new DiscoveryTable(time, loggerFactory.CreateLogger("RaftMq.Discovery"));
    }

    /// <summary>
    /// Gets the id the observer listens under. It is never announced.
    /// </summary>
    public NodeId Id { get; } = NodeId.New();

    /// <summary>
    /// Gets the name of the cluster the observer watches.
    /// </summary>
    public string ClusterName { get; }

    /// <summary>
    /// Gets the nodes heard so far, ordered by id. Each read returns a new snapshot; a node stays in
    /// it after it goes silent, so check <see cref="DiscoveredNode.LastSeen"/>.
    /// </summary>
    public IReadOnlyList<DiscoveredNode> Nodes => _table.Nodes;

    /// <summary>
    /// Starts watching the cluster <paramref name="clusterName"/> over <paramref name="transport"/>.
    /// </summary>
    /// <param name="clusterName">The cluster's name.</param>
    /// <param name="transport">A transport that has not been started. The observer owns it.</param>
    /// <param name="timeProvider">The clock for <see cref="DiscoveredNode.LastSeen"/>; the system clock by default.</param>
    /// <param name="loggerFactory">The logger factory; none by default.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The running observer.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clusterName"/> or <paramref name="transport"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="clusterName"/> is empty.</exception>
    public static async Task<DiscoveryObserver> StartAsync(
        string clusterName,
        ITransport transport,
        TimeProvider? timeProvider = null,
        ILoggerFactory? loggerFactory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(clusterName);
        ArgumentNullException.ThrowIfNull(transport);
        var observer = new DiscoveryObserver(
            clusterName,
            transport,
            timeProvider ?? TimeProvider.System,
            loggerFactory ?? NullLoggerFactory.Instance);
        try
        {
            var context = new TransportContext(clusterName, observer.Id, observer.OnMessageAsync);
            await transport.StartAsync(context, cancellationToken).ConfigureAwait(false);
            return observer;
        }
        catch
        {
            await observer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Stops watching and disposes the transport.
    /// </summary>
    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? _transport.DisposeAsync() : default;

    private ValueTask OnMessageAsync(InboundMessage message)
    {
        if (_filter.TryAccept(message.Payload, out var envelope) && envelope.IsBroadcast)
        {
            _table.Observe(envelope);
        }

        return default;
    }
}
