namespace RaftMq.Messages;

/// <summary>
/// A follower forwards an application's proposal to the leader.
/// </summary>
/// <param name="ProposalId">The proposal's id, which makes a duplicate or retried proposal apply once.</param>
/// <param name="AckedUpTo">
/// The client's floor: the highest sequence at or below which the client has received every result.
/// </param>
/// <param name="Command">The application's command, opaque to the engine.</param>
public sealed record ForwardProposal(ProposalId ProposalId, long AckedUpTo, ReadOnlyMemory<byte> Command) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.ForwardProposal;
}

/// <summary>
/// The answer to a <see cref="ForwardProposal"/>.
/// </summary>
/// <param name="ProposalId">The id of the proposal this answers.</param>
/// <param name="Status">What happened to the proposal.</param>
/// <param name="Result">
/// When <paramref name="Status"/> is <see cref="ForwardProposalStatus.Applied"/>, the state machine's result. When it is
/// <see cref="ForwardProposalStatus.Failed"/>, the UTF-8 text of the exception's full type name, a line feed and its message.
/// Otherwise empty.
/// </param>
/// <param name="LeaderId">When <paramref name="Status"/> is <see cref="ForwardProposalStatus.NotLeader"/>, the leader the sender knows of, if any.</param>
public sealed record ForwardProposalResult(
    ProposalId ProposalId,
    ForwardProposalStatus Status,
    ReadOnlyMemory<byte> Result,
    NodeId? LeaderId) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.ForwardProposalResult;
}

/// <summary>
/// What happened to a forwarded proposal.
/// </summary>
public enum ForwardProposalStatus
{
    /// <summary>The proposal was committed and applied; the result holds the state machine's answer.</summary>
    Applied = 0,

    /// <summary>The recipient is not the leader; the proposer may retry with the same id.</summary>
    NotLeader = 1,

    /// <summary>
    /// The leader did not accept the proposal, for example because it is leaving or the command is
    /// too large, or it lost the proposal's entry, so the outcome is unknown. The proposer may
    /// retry with the same id.
    /// </summary>
    Rejected = 2,

    /// <summary>
    /// The proposal was committed, and the leader's state machine threw applying it. The entry
    /// counts as applied; the result holds the exception's type name and message.
    /// </summary>
    Failed = 3,
}
