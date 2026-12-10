using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Discovery;

/// <summary>
/// The nodes heard on the control channel, keyed by id, with what they last said and when.
/// Safe to use from any thread: transports deliver messages concurrently.
/// </summary>
internal sealed partial class DiscoveryTable(TimeProvider time, ILogger logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<NodeId, DiscoveredNode> _nodes = [];
    private ImmutableArray<DiscoveredNode> _snapshot = [];
    private bool _changed;

    /// <summary>
    /// Gets the nodes heard so far, ordered by id. Each read returns a snapshot.
    /// </summary>
    public IReadOnlyList<DiscoveredNode> Nodes
    {
        get
        {
            lock (_gate)
            {
                if (_changed)
                {
                    _snapshot = [.. _nodes.Values.OrderBy(n => n.Id)];
                    _changed = false;
                }

                return _snapshot;
            }
        }
    }

    /// <summary>
    /// Records an <see cref="Announce"/> or <see cref="Heartbeat"/>; ignores any other message.
    /// </summary>
    /// <returns><see langword="true"/> if the sender was not known before.</returns>
    public bool Observe(Envelope envelope)
    {
        if (envelope.Body is not (Announce or Heartbeat))
        {
            return false;
        }

        var now = time.GetUtcNow();
        bool isNew;
        lock (_gate)
        {
            isNew = !_nodes.TryGetValue(envelope.From, out var known);
            _nodes[envelope.From] = envelope.Body switch
            {
                Announce announce => new DiscoveredNode(
                    envelope.From,
                    envelope.Incarnation,
                    envelope.Term,
                    known?.IsLeader ?? false,
                    announce.LibraryVersion,
                    announce.StartedAt,
                    announce.Metadata,
                    known?.FirstSeen ?? now,
                    now),
                Heartbeat heartbeat => new DiscoveredNode(
                    envelope.From,
                    envelope.Incarnation,
                    envelope.Term,
                    heartbeat.IsLeader,
                    known?.LibraryVersion,
                    known?.StartedAt,
                    known?.Metadata ?? ImmutableDictionary<string, string>.Empty,
                    known?.FirstSeen ?? now,
                    now),
                _ => throw new InvalidOperationException("Unreachable: filtered above."),
            };
            _changed = true;
        }

        if (isNew)
        {
            LogDiscovered(logger, envelope.From, envelope.Type);
        }

        return isNew;
    }

    [LoggerMessage(EventId = 3001, Level = LogLevel.Debug, Message = "Discovered node {Node} from its {Type}.")]
    private static partial void LogDiscovered(ILogger logger, NodeId node, MessageType type);
}
