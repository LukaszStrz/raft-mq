namespace RaftMq;

/// <summary>
/// Thrown when an operation needs the leader and this node is not the leader, and the request
/// cannot be forwarded (forwarding is disabled or the leader is unknown).
/// </summary>
public sealed class NotLeaderException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception with a default message and no known leader.
    /// </summary>
    public NotLeaderException()
        : base("This node is not the leader, and the leader is unknown.")
    {
    }

    /// <summary>
    /// Creates the exception for a known leader, with a default message.
    /// </summary>
    /// <param name="leaderId">The current leader.</param>
    public NotLeaderException(NodeId leaderId)
        : base($"This node is not the leader; the leader is {leaderId}.")
    {
        LeaderId = leaderId;
    }

    /// <summary>
    /// Creates the exception with a message and no known leader.
    /// </summary>
    /// <param name="message">The error message.</param>
    public NotLeaderException(string? message)
        : base(message)
    {
    }

    /// <summary>
    /// Creates the exception with a message, an inner exception and no known leader.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public NotLeaderException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Gets the current leader, or <see langword="null"/> if this node does not know it.
    /// </summary>
    public NodeId? LeaderId { get; }
}

/// <summary>
/// Thrown when a proposal timed out, was cancelled or was skipped, so the command may or may not
/// have been applied. Retrying with the same <see cref="RaftMq.ProposalId"/> within the proposal
/// retry window is safe.
/// </summary>
public sealed class ProposalOutcomeUnknownException : Exception
{
    /// <summary>
    /// Creates the exception with a default message.
    /// </summary>
    public ProposalOutcomeUnknownException()
        : this(DefaultMessage)
    {
    }

    /// <summary>
    /// Creates the exception with a message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public ProposalOutcomeUnknownException(string? message)
        : base(message)
    {
    }

    /// <summary>
    /// Creates the exception with a message and an inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this one, such as an <see cref="OperationCanceledException"/>.</param>
    public ProposalOutcomeUnknownException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Creates the exception for a proposal.
    /// </summary>
    /// <param name="proposalId">The proposal whose outcome is unknown.</param>
    public ProposalOutcomeUnknownException(ProposalId proposalId)
        : this(proposalId, innerException: null)
    {
    }

    /// <summary>
    /// Creates the exception for a proposal, with an inner exception.
    /// </summary>
    /// <param name="proposalId">The proposal whose outcome is unknown.</param>
    /// <param name="innerException">The exception that caused this one, such as an <see cref="OperationCanceledException"/>.</param>
    public ProposalOutcomeUnknownException(ProposalId proposalId, Exception? innerException)
        : base($"The outcome of proposal {proposalId} is unknown: it may or may not have been applied. Retrying with the same proposal id is safe.", innerException)
    {
        ProposalId = proposalId;
    }

    /// <summary>
    /// Gets the proposal whose outcome is unknown. <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/>
    /// always sets it, so the caller can retry with it; it is <see langword="null"/> when a retry
    /// found the proposal already settled, and retrying is no longer safe.
    /// </summary>
    public ProposalId? ProposalId { get; }

    private const string DefaultMessage = "The outcome of the proposal is unknown: it may or may not have been applied.";
}

/// <summary>
/// Thrown on a follower when it forwarded a proposal to the leader, and the leader's
/// <see cref="IStateMachine.ApplyAsync"/> threw applying the command, or for a duplicate of a
/// proposal whose first apply threw. The entry counts as applied: the exception is the command's
/// outcome, as the original exception would be on the leader.
/// </summary>
public sealed class RemoteApplyException : Exception
{
    /// <summary>
    /// Creates the exception with a default message.
    /// </summary>
    public RemoteApplyException()
        : this(DefaultMessage)
    {
    }

    /// <summary>
    /// Creates the exception with a message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public RemoteApplyException(string? message)
        : base(message)
    {
    }

    /// <summary>
    /// Creates the exception with a message and an inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public RemoteApplyException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Creates the exception for what the leader's state machine threw.
    /// </summary>
    /// <param name="exceptionType">The full type name of the exception the leader's state machine threw.</param>
    /// <param name="message">That exception's message.</param>
    public RemoteApplyException(string exceptionType, string? message)
        : base(message)
    {
        ExceptionType = exceptionType;
    }

    /// <summary>
    /// Gets the full type name of the exception the leader's state machine threw, such as
    /// <c>System.FormatException</c>, if known.
    /// </summary>
    public string? ExceptionType { get; }

    private const string DefaultMessage = "The leader's state machine threw applying the command; the command counts as applied.";
}

/// <summary>
/// Thrown when the leader cannot start a membership change yet: another change is not committed,
/// the leader has not committed the first entry of its term, or it is handing over leadership.
/// Membership changes are made one at a time; try again once the earlier one is done.
/// </summary>
public sealed class MembershipChangeInProgressException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception with a default message.
    /// </summary>
    public MembershipChangeInProgressException()
        : base("Another membership change is in progress. Try again once it is committed.")
    {
    }

    /// <summary>
    /// Creates the exception with a message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public MembershipChangeInProgressException(string? message)
        : base(message)
    {
    }

    /// <summary>
    /// Creates the exception with a message and an inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public MembershipChangeInProgressException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
