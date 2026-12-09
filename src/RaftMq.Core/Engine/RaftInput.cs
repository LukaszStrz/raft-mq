using RaftMq.Messages;

namespace RaftMq.Engine;

/// <summary>
/// An input to <see cref="RaftStateMachine.Step"/>: something that happened to the node.
/// </summary>
internal abstract record RaftInput
{
    private protected RaftInput()
    {
    }
}

/// <summary>
/// A Raft message from another node that passed the inbound envelope checks (protocol version,
/// cluster and incarnation).
/// </summary>
internal sealed record ReceivedMessage : RaftInput
{
    /// <summary>
    /// Creates a received message.
    /// </summary>
    /// <param name="from">The sender.</param>
    /// <param name="term">The sender's term, from the envelope.</param>
    /// <param name="body">The message body.</param>
    /// <exception cref="ArgumentException"><paramref name="from"/> is the all-zero node id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="term"/> is negative.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="body"/> is null.</exception>
    public ReceivedMessage(NodeId from, long term, MessageBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(term);
        if (from == default)
        {
            throw new ArgumentException("The sender must be a valid node id.", nameof(from));
        }

        From = from;
        Term = term;
        Body = body;
    }

    /// <summary>
    /// Gets the sender.
    /// </summary>
    public NodeId From { get; }

    /// <summary>
    /// Gets the sender's term. The envelope guarantees it is not negative, but it can be any value
    /// up to <see cref="long.MaxValue"/>.
    /// </summary>
    public long Term { get; }

    /// <summary>
    /// Gets the message body.
    /// </summary>
    public MessageBody Body { get; }

    /// <summary>
    /// Creates the input for an accepted envelope.
    /// </summary>
    /// <param name="envelope">The envelope.</param>
    /// <returns>The input carrying the envelope's sender, term and body.</returns>
    public static ReceivedMessage FromEnvelope(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new ReceivedMessage(envelope.From, envelope.Term, envelope.Body);
    }
}

/// <summary>
/// Time has passed. The node loop steps a tick no later than
/// <see cref="RaftStateMachine.NextDeadline"/>; extra ticks are harmless.
/// </summary>
internal sealed record Tick : RaftInput
{
    private Tick()
    {
    }

    /// <summary>
    /// Gets the only tick instance.
    /// </summary>
    public static Tick Instance { get; } = new();
}
