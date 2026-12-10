namespace RaftMq.Engine;

/// <content>
/// CheckQuorum (dissertation §6.2): a leader that has not heard from a majority of voters within
/// the shortest election timeout steps down. Followers that stopped hearing from it may start an
/// election from that moment on, and a leader cut off with a minority would otherwise keep
/// accepting work it can never commit.
/// </content>
internal sealed partial class RaftStateMachine
{
    private readonly Dictionary<NodeId, DateTimeOffset> _followerContacts = [];

    /// <summary>
    /// Records that a voter answered this node as leader of the current term.
    /// </summary>
    private void RecordFollowerContact(NodeId follower, long term, DateTimeOffset now)
    {
        if (Role == RaftRole.Leader && term == CurrentTerm && follower != Self && Configuration.IsVoter(follower))
        {
            _followerContacts[follower] = now;
        }
    }

    /// <summary>
    /// Starts the contact record of a new leader: the voters that granted it their vote were heard
    /// from now, the others not at all.
    /// </summary>
    private void ResetFollowerContacts(DateTimeOffset now)
    {
        _followerContacts.Clear();
        foreach (var voter in Configuration.Voters)
        {
            if (voter != Self)
            {
                _followerContacts[voter] = _votesGranted.Contains(voter) ? now : DateTimeOffset.MinValue;
            }
        }
    }

    /// <summary>
    /// Gets the time at which the leader no longer has a majority heard from within the shortest
    /// election timeout, unless it hears from more voters first; <see cref="DateTimeOffset.MaxValue"/>
    /// when the leader is a majority by itself.
    /// </summary>
    private DateTimeOffset QuorumDeadline()
    {
        // The leader counts itself, so it needs Quorum - 1 other voters. The latest moment at which
        // that many were still recent is the (Quorum - 1)-th most recent contact.
        var needed = Quorum - 1;
        if (needed <= 0)
        {
            return DateTimeOffset.MaxValue;
        }

        if (_followerContacts.Count < needed)
        {
            return DateTimeOffset.MinValue;
        }

        var contacts = _followerContacts.Values.ToArray();
        Array.Sort(contacts);
        return contacts[^needed] + _timing.ElectionTimeoutMin;
    }

    private void StepDownForLostQuorum(DateTimeOffset now)
    {
        // Same term and vote: nothing to persist. The election timer starts afresh.
        BecomeFollower(CurrentTerm, leader: null, now);
        _followerContacts.Clear();
    }
}
