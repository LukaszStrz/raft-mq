namespace RaftMq.Messages;

/// <summary>
/// The wrapper around every payload on the wire: protocol version, cluster, sender, recipient,
/// term, incarnation and the type-specific body.
/// </summary>
public sealed record Envelope
{
    /// <summary>
    /// Creates an envelope.
    /// </summary>
    /// <param name="version">The sender's protocol version.</param>
    /// <param name="cluster">The cluster name.</param>
    /// <param name="from">The sender.</param>
    /// <param name="to">The recipient, or <see langword="null"/> for a broadcast.</param>
    /// <param name="term">The sender's current term.</param>
    /// <param name="incarnation">The sender's cluster incarnation, or an empty string while it discovers.</param>
    /// <param name="body">The type-specific body.</param>
    /// <exception cref="ArgumentNullException"><paramref name="cluster"/>, <paramref name="incarnation"/> or <paramref name="body"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="cluster"/> is empty, or <paramref name="from"/> or <paramref name="to"/> is the
    /// all-zero <c>default</c> node id.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="term"/> is negative.</exception>
    public Envelope(
        ProtocolVersion version,
        string cluster,
        NodeId from,
        NodeId? to,
        long term,
        string incarnation,
        MessageBody body)
    {
        ArgumentException.ThrowIfNullOrEmpty(cluster);
        ArgumentNullException.ThrowIfNull(incarnation);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(term);
        if (from == default)
        {
            throw new ArgumentException("The sender must be a valid node id.", nameof(from));
        }

        if (to == default(NodeId))
        {
            throw new ArgumentException("The recipient must be a valid node id, or null for a broadcast.", nameof(to));
        }

        Version = version;
        Cluster = cluster;
        From = from;
        To = to;
        Term = term;
        Incarnation = incarnation;
        Body = body;
    }

    /// <summary>
    /// Gets the sender's protocol version (<c>v</c>). A receiver drops a message whose version
    /// differs from its own.
    /// </summary>
    public ProtocolVersion Version { get; }

    /// <summary>
    /// Gets the cluster name (<c>cluster</c>). A receiver checks it even though the broker topology
    /// already keeps clusters apart.
    /// </summary>
    public string Cluster { get; }

    /// <summary>
    /// Gets the sender (<c>from</c>).
    /// </summary>
    public NodeId From { get; }

    /// <summary>
    /// Gets the recipient (<c>to</c>), or <see langword="null"/> for a broadcast.
    /// </summary>
    public NodeId? To { get; }

    /// <summary>
    /// Gets whether the message is a broadcast, that is, it has no recipient.
    /// </summary>
    public bool IsBroadcast => To is null;

    /// <summary>
    /// Gets the message type (<c>type</c>), which always matches <see cref="Body"/>.
    /// </summary>
    public MessageType Type => Body.Type;

    /// <summary>
    /// Gets the sender's current term (<c>term</c>).
    /// </summary>
    public long Term { get; }

    /// <summary>
    /// Gets the id of the cluster instance the sender belongs to (<c>incarnation</c>): a hash of the
    /// bootstrap configuration, or an empty string while the sender discovers. Raft messages from
    /// another incarnation are dropped.
    /// </summary>
    public string Incarnation { get; }

    /// <summary>
    /// Gets the type-specific body (<c>body</c>).
    /// </summary>
    public MessageBody Body { get; }
}
