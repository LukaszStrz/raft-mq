namespace RaftMq.Messages;

/// <summary>
/// A candidate, or a pre-candidate when <paramref name="PreVote"/> is set, asks for a vote. The
/// candidate is the envelope's sender and its term is the envelope's term.
/// </summary>
/// <param name="LastLogIndex">The index of the candidate's last log entry, or 0 if its log is empty.</param>
/// <param name="LastLogTerm">The term of the candidate's last log entry, or 0 if its log is empty.</param>
/// <param name="PreVote">
/// Whether this is a PreVote: the candidate asks whether it would win an election in the next term.
/// A PreVote never changes the receiver's term or vote.
/// </param>
/// <param name="LeadershipTransfer">
/// Whether the election was started by <see cref="TimeoutNow"/>, so receivers grant the vote even
/// though they heard from the current leader recently.
/// </param>
public sealed record RequestVote(long LastLogIndex, long LastLogTerm, bool PreVote, bool LeadershipTransfer) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.RequestVote;
}

/// <summary>
/// The answer to a <see cref="RequestVote"/>. The envelope's term is the voter's current term.
/// </summary>
/// <param name="VoteGranted">Whether the voter granted the vote.</param>
/// <param name="PreVote">Whether this answers a PreVote.</param>
public sealed record RequestVoteResult(bool VoteGranted, bool PreVote) : MessageBody
{
    /// <inheritdoc/>
    public override MessageType Type => MessageType.RequestVoteResult;
}
