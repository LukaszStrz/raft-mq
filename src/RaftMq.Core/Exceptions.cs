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
        : this(leaderId: null)
    {
    }

    /// <summary>
    /// Creates the exception with a default message.
    /// </summary>
    /// <param name="leaderId">The current leader, if this node knows it.</param>
    public NotLeaderException(NodeId? leaderId)
        : base(leaderId is { } id ? $"This node is not the leader; the leader is {id}." : "This node is not the leader, and the leader is unknown.")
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
    /// Gets the proposal whose outcome is unknown, if known.
    /// </summary>
    public ProposalId? ProposalId { get; }

    private const string DefaultMessage = "The outcome of the proposal is unknown: it may or may not have been applied.";
}
