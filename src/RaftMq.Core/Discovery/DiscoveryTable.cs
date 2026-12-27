using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Discovery;

/// <summary>
/// The nodes heard on the control channel, keyed by id, with what they last said and when.
/// Safe to use from any thread: transports deliver messages concurrently.
/// </summary>
/// <remarks>
/// Anyone who can publish on the control channel can make up node ids, so the table is bounded:
/// it holds at most <see cref="Capacity"/> nodes and drops the one heard longest ago to make room
/// (live nodes are heard every discovery interval, so they stay), and it ignores a
/// message whose incarnation is over <see cref="MaxIncarnationLength"/>, and an <see cref="Announce"/>
/// whose version or metadata is over <see cref="MaxMetadataEntries"/>, <see cref="MaxMetadataLength"/>
/// or <see cref="MaxLibraryVersionLength"/>.
/// </remarks>
internal sealed partial class DiscoveryTable(TimeProvider time, ILogger logger, int capacity = DiscoveryTable.Capacity)
{
    /// <summary>
    /// How many nodes the table holds at most.
    /// </summary>
    public const int Capacity = 1024;

    /// <summary>
    /// How many metadata key/values a node may announce.
    /// </summary>
    public const int MaxMetadataEntries = 64;

    /// <summary>
    /// How many characters a node's metadata keys and values may hold in total.
    /// </summary>
    public const int MaxMetadataLength = 8192;

    /// <summary>
    /// How long an announced library version may be.
    /// </summary>
    public const int MaxLibraryVersionLength = 256;

    /// <summary>The longest incarnation kept, in characters. A real one is 32 hex characters.</summary>
    public const int MaxIncarnationLength = 64;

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

        if (envelope.Incarnation.Length > MaxIncarnationLength || (envelope.Body is Announce announced && !WithinLimits(announced)))
        {
            LogRejected(logger, envelope.Type, envelope.From);
            return false;
        }

        var now = time.GetUtcNow();
        bool isNew;
        lock (_gate)
        {
            isNew = !_nodes.TryGetValue(envelope.From, out var known);
            if (isNew && _nodes.Count >= capacity)
            {
                _nodes.Remove(_nodes.Values.MinBy(n => n.LastSeen)!.Id);
            }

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

    /// <summary>
    /// Whether an announce's version and metadata fit the table's limits, and no metadata value is null
    /// (JSON can carry one although the type does not allow it).
    /// </summary>
    internal static bool WithinLimits(Announce announce) =>
        announce.LibraryVersion.Length <= MaxLibraryVersionLength
        && announce.Metadata.Count <= MaxMetadataEntries
        && announce.Metadata.Values.All(value => value is not null)
        && announce.Metadata.Sum(pair => (long)pair.Key.Length + pair.Value.Length) <= MaxMetadataLength;

    [LoggerMessage(EventId = 3002, Level = LogLevel.Debug, Message = "Ignored {Type} from {Node}: its incarnation, version or metadata is invalid or over the limits.")]
    private static partial void LogRejected(ILogger logger, MessageType type, NodeId node);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Debug, Message = "Discovered node {Node} from its {Type}.")]
    private static partial void LogDiscovered(ILogger logger, NodeId node, MessageType type);
}
