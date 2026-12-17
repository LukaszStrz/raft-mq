using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Leadership transfer (dissertation §3.10). The leader stops accepting proposals, brings the
/// target's log up to its own and sends it <see cref="TimeoutNow"/>. The target starts an election
/// at once, without a PreVote round, and wins it because its log is as up to date as the leader's.
/// The leader steps down when the target's RequestVote raises the term. A transfer that has not
/// ended within the shortest election timeout is abandoned and the leader takes proposals again.
/// </content>
internal sealed partial class RaftStateMachine
{
    private NodeId? _transferTarget;
    private DateTimeOffset _transferDeadline;
    private bool _timeoutNowSent;

    /// <summary>
    /// Gets the voter this leader is handing leadership to, or <see langword="null"/> when no
    /// transfer is in progress. While it is set the leader appends no proposals.
    /// </summary>
    public NodeId? TransferTarget => _transferTarget;

    private void HandleTransferLeadership(TransferLeadership transfer, DateTimeOffset now)
    {
        if (Role != RaftRole.Leader || _transferTarget is not null)
        {
            return;
        }

        var target = transfer.Target ?? MostUpToDateVoter();
        if (target is not { } chosen || chosen == Self || !Configuration.IsVoter(chosen) || !_progress.TryGetValue(chosen, out var progress))
        {
            return;
        }

        _transferTarget = chosen;
        _transferDeadline = now + _timing.ElectionTimeoutMin;
        _timeoutNowSent = false;
        if (!SendTimeoutNowIfCaughtUp())
        {
            SendAppend(chosen, progress);
        }
    }

    /// <summary>
    /// Picks the voter with the highest match index, the one that needs the least catching up.
    /// Ties go to the lowest node id, so the choice is reproducible. Voters this leader heard ask
    /// to leave are skipped: they refuse to take over (<see cref="HandleTimeoutNow"/>).
    /// </summary>
    private NodeId? MostUpToDateVoter()
    {
        NodeId? best = null;
        var bestMatch = -1L;
        foreach (var voter in Configuration.Voters)
        {
            if (voter != Self && !_leavers.ContainsKey(voter) && _progress.TryGetValue(voter, out var progress) && progress.MatchIndex > bestMatch)
            {
                best = voter;
                bestMatch = progress.MatchIndex;
            }
        }

        return best;
    }

    /// <summary>
    /// Sends <see cref="TimeoutNow"/> once the target holds the whole log, unless it was already
    /// sent in this heartbeat round.
    /// </summary>
    /// <returns>Whether the target holds the whole log.</returns>
    private bool SendTimeoutNowIfCaughtUp()
    {
        if (_transferTarget is not { } target || _progress[target].MatchIndex != _log.LastIndex)
        {
            return false;
        }

        if (!_timeoutNowSent)
        {
            Send(target, new TimeoutNow());
            _timeoutNowSent = true;
        }

        return true;
    }

    /// <summary>
    /// Abandons a transfer that is past its deadline.
    /// </summary>
    private void CheckTransferDeadline(DateTimeOffset now)
    {
        if (_transferTarget is not null && now >= _transferDeadline)
        {
            EndTransfer();
        }
    }

    /// <summary>
    /// Called at each heartbeat round, so a lost <see cref="TimeoutNow"/> is sent again.
    /// </summary>
    private void ResendTimeoutNow()
    {
        _timeoutNowSent = false;
        SendTimeoutNowIfCaughtUp();
    }

    private void EndTransfer()
    {
        _transferTarget = null;
        _timeoutNowSent = false;
    }

    private void HandleTimeoutNow(NodeId from, long term, DateTimeOffset now)
    {
        // Only this term's leader may start the election, and only once: the election raises the
        // term, so a duplicate or late TimeoutNow is stale by then. A leaving node does not take
        // over: two leaving voters would otherwise hand leadership back and forth, each handing
        // it over as soon as it leads, and the cluster would never get to remove either of them.
        // The leader abandons the transfer after the shortest election timeout and, if it is
        // leaving too, removes itself instead.
        if (term != CurrentTerm || Role != RaftRole.Follower || Leader != from || IsLeaving)
        {
            return;
        }

        StartElection(now, leadershipTransfer: true);
    }
}
