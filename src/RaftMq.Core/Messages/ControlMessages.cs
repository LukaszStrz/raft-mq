using System.Collections.Immutable;

namespace RaftMq.Messages;

/// <summary>
/// A node announces itself on the control channel when it starts. The node is the envelope's sender.
/// </summary>
/// <param name="LibraryVersion">The raft-mq library version the node runs, for diagnostics.</param>
/// <param name="StartedAt">When the node started.</param>
/// <param name="Metadata">Free-form key/values from the application, such as host or zone.</param>
/// <param name="ProposedSet">
/// While bootstrapping with <c>ExpectInitialMembers(n)</c>, the node's proposed initial set;
/// otherwise empty.
/// </param>
public sealed record Announce(
    string LibraryVersion,
    DateTimeOffset StartedAt,
    ImmutableDictionary<string, string> Metadata,
    ImmutableSortedSet<NodeId> ProposedSet) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.Announce;
}

/// <summary>
/// A node's periodic discovery heartbeat on the control channel. The node is the envelope's sender,
/// and the envelope carries its incarnation.
/// </summary>
/// <param name="IsLeader">Whether the sender is the leader of its incarnation.</param>
/// <param name="ProposedSet">While bootstrapping, the node's proposed initial set; otherwise empty.</param>
/// <param name="LockedSet">
/// The bootstrap set the node has locked, repeated in every heartbeat because a single
/// <see cref="BootstrapLock"/> may be lost; empty if it has not locked one.
/// </param>
/// <param name="IncarnationSet">
/// The committed bootstrap set whose hash is the sender's incarnation, so another cluster of the
/// same name can detect a split bootstrap; empty while the sender discovers.
/// </param>
public sealed record Heartbeat(
    bool IsLeader,
    ImmutableSortedSet<NodeId> ProposedSet,
    ImmutableSortedSet<NodeId> LockedSet,
    ImmutableSortedSet<NodeId> IncarnationSet) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.Heartbeat;
}

/// <summary>
/// The sender leaves the cluster gracefully and asks the leader to remove it. The body has no fields.
/// </summary>
public sealed record Leave : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.Leave;
}

/// <summary>
/// The sender locks a bootstrap set: it will never propose another one.
/// </summary>
/// <param name="Set">The locked initial set.</param>
public sealed record BootstrapLock(ImmutableSortedSet<NodeId> Set) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.BootstrapLock;
}

/// <summary>
/// The leader tells the recipient that its removal has committed, so it wipes its storage, takes a
/// new node id and starts discovery again. The body has no fields.
/// </summary>
public sealed record Removed : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.Removed;
}
