namespace RaftMq.Messages;

/// <summary>
/// The type-specific body of an <see cref="Envelope"/>. There is one sealed subtype per
/// <see cref="MessageType"/>.
/// </summary>
/// <remarks>
/// Bodies are plain data. Their values come from the wire, so the engine validates them where it
/// uses them. Collection members compare by reference in record equality.
/// </remarks>
public abstract record MessageBody
{
    private protected MessageBody()
    {
    }

    /// <summary>
    /// Gets the message type this body belongs to.
    /// </summary>
    public abstract MessageType Type { get; }
}
