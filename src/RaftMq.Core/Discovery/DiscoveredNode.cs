using System.Collections.Immutable;

namespace RaftMq.Discovery;

/// <summary>
/// A node heard on the cluster's control channel: what its latest <see cref="Messages.Announce"/>
/// and <see cref="Messages.Heartbeat"/> said, and when it was last heard.
/// </summary>
/// <remarks>
/// Discovery reports which nodes exist; it never changes who votes. A node appears here even if it
/// is not a member of the configuration, or belongs to another incarnation of the cluster.
/// The values are what the node said about itself, so a broken or hostile publisher on the broker
/// can fake them (see the spec's Security section).
/// </remarks>
public sealed class DiscoveredNode
{
    internal DiscoveredNode(
        NodeId id,
        string incarnation,
        long term,
        bool isLeader,
        string? libraryVersion,
        DateTimeOffset? startedAt,
        ImmutableDictionary<string, string> metadata,
        DateTimeOffset firstSeen,
        DateTimeOffset lastSeen)
    {
        Id = id;
        Incarnation = incarnation;
        Term = term;
        IsLeader = isLeader;
        LibraryVersion = libraryVersion;
        StartedAt = startedAt;
        Metadata = metadata;
        FirstSeen = firstSeen;
        LastSeen = lastSeen;
    }

    /// <summary>
    /// Gets the node's id.
    /// </summary>
    public NodeId Id { get; }

    /// <summary>
    /// Gets the incarnation the node reported last: the id of the cluster instance it belongs to,
    /// or an empty string while it discovers.
    /// </summary>
    public string Incarnation { get; }

    /// <summary>
    /// Gets the term the node reported last.
    /// </summary>
    public long Term { get; }

    /// <summary>
    /// Gets whether the node's latest heartbeat said it leads its incarnation. It is
    /// <see langword="false"/> until a heartbeat arrives.
    /// </summary>
    public bool IsLeader { get; }

    /// <summary>
    /// Gets the raft-mq version the node runs, or <see langword="null"/> until its
    /// <see cref="Messages.Announce"/> arrives.
    /// </summary>
    public string? LibraryVersion { get; }

    /// <summary>
    /// Gets when the node started, or <see langword="null"/> until its
    /// <see cref="Messages.Announce"/> arrives.
    /// </summary>
    public DateTimeOffset? StartedAt { get; }

    /// <summary>
    /// Gets the application's key/values for the node, such as host or zone. It is empty until the
    /// node's <see cref="Messages.Announce"/> arrives.
    /// </summary>
    public ImmutableDictionary<string, string> Metadata { get; }

    /// <summary>
    /// Gets when this observer first heard the node, by its own clock.
    /// </summary>
    public DateTimeOffset FirstSeen { get; }

    /// <summary>
    /// Gets when this observer last heard the node, by its own clock.
    /// </summary>
    public DateTimeOffset LastSeen { get; }
}
