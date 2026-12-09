namespace RaftMq.Messages;

/// <summary>
/// A follower asks the leader for a read index, for <c>ReadBarrierAsync</c>.
/// </summary>
/// <param name="RequestId">Matches the answer to the request.</param>
public sealed record ReadIndex(Guid RequestId) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.ReadIndex;
}

/// <summary>
/// The answer to a <see cref="ReadIndex"/>. The leader answers only after it has committed an entry
/// in its current term and confirmed its leadership with a quorum.
/// </summary>
/// <param name="RequestId">The id of the request this answers.</param>
/// <param name="Success">Whether the sender is still the leader and confirmed it.</param>
/// <param name="CommitIndex">On success, the leader's commit index: the follower waits until it has applied up to it.</param>
public sealed record ReadIndexResult(Guid RequestId, bool Success, long CommitIndex) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.ReadIndexResult;
}
