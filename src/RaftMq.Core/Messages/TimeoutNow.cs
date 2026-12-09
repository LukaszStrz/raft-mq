namespace RaftMq.Messages;

/// <summary>
/// The leader tells the recipient to start an election right away, to hand leadership over to it.
/// The body has no fields.
/// </summary>
public sealed record TimeoutNow : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.TimeoutNow;
}
