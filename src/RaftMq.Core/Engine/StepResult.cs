using System.Collections.Immutable;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <summary>
/// What the node must do after one <see cref="RaftStateMachine.Step"/>.
/// </summary>
/// <remarks>
/// Durability barrier: when <see cref="Persist"/> is set, the node writes it and sends
/// <see cref="Messages"/> only after that write (and every earlier one) is durable, because the
/// messages may reveal the new term or vote.
/// </remarks>
internal sealed class StepResult
{
    /// <summary>
    /// Creates a step result.
    /// </summary>
    /// <param name="persist">The term and vote to persist, or <see langword="null"/> if they did not change.</param>
    /// <param name="messages">The messages to send, in order.</param>
    /// <param name="statusChanged">The new status if the role, term or leader changed, otherwise <see langword="null"/>.</param>
    public StepResult(TermAndVote? persist, ImmutableArray<OutboundMessage> messages, RaftStatus? statusChanged)
    {
        Persist = persist;
        Messages = messages.IsDefault ? [] : messages;
        StatusChanged = statusChanged;
    }

    /// <summary>
    /// Gets the result of a step that changed nothing.
    /// </summary>
    public static StepResult None { get; } = new(null, [], null);

    /// <summary>
    /// Gets the term and vote to persist before <see cref="Messages"/> are sent, or
    /// <see langword="null"/> if they did not change.
    /// </summary>
    public TermAndVote? Persist { get; }

    /// <summary>
    /// Gets the messages to send, in order.
    /// </summary>
    public ImmutableArray<OutboundMessage> Messages { get; }

    /// <summary>
    /// Gets the node's new status if its role, term or known leader changed in this step, otherwise
    /// <see langword="null"/>.
    /// </summary>
    public RaftStatus? StatusChanged { get; }

    /// <summary>
    /// Gets whether the step changed nothing.
    /// </summary>
    public bool IsEmpty => Persist is null && Messages.IsEmpty && StatusChanged is null;
}

/// <summary>
/// A message to send to one node. The node wraps it in an <see cref="Envelope"/>.
/// </summary>
/// <param name="To">The recipient.</param>
/// <param name="Term">The sender's term, for the envelope.</param>
/// <param name="Body">The message body.</param>
internal readonly record struct OutboundMessage(NodeId To, long Term, MessageBody Body);

/// <summary>
/// The durable Raft state that changes on elections.
/// </summary>
/// <param name="Term">The current term.</param>
/// <param name="VotedFor">The node voted for in <paramref name="Term"/>, or <see langword="null"/>.</param>
internal readonly record struct TermAndVote(long Term, NodeId? VotedFor);

/// <summary>
/// The node's role, term and known leader.
/// </summary>
/// <param name="Role">The node's role.</param>
/// <param name="Term">The node's current term.</param>
/// <param name="Leader">The leader of <paramref name="Term"/> if known, otherwise <see langword="null"/>.</param>
internal readonly record struct RaftStatus(RaftRole Role, long Term, NodeId? Leader);
