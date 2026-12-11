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
    /// Records that a member answered this node as leader of the current term. Learners are
    /// recorded too: they count once promoted, and a learner is promoted only while it answers.
    /// </summary>
    private void RecordFollowerContact(NodeId follower, long term, DateTimeOffset now)
    {
        if (Role == RaftRole.Leader && term == CurrentTerm && follower != Self && Configuration.IsMember(follower))
        {
            _followerContacts[follower] = now;
            RecordSeen(follower, now);
        }
    }

    /// <summary>
    /// Starts the contact record of a new leader: the voters that granted it their vote were heard
    /// from now, the other members not at all.
    /// </summary>
    private void ResetFollowerContacts(DateTimeOffset now)
    {
        _followerContacts.Clear();
        foreach (var voter in Configuration.Voters)
        {
            if (voter != Self && _votesGranted.Contains(voter))
            {
                _followerContacts[voter] = now;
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
        // A leader that is a voter counts itself, so it needs Quorum - 1 other voters; one that is
        // being removed needs Quorum. The latest moment at which that many were still recent is the
        // n-th most recent contact.
        var needed = Configuration.IsVoter(Self) ? Quorum - 1 : Quorum;
        if (needed <= 0)
        {
            return DateTimeOffset.MaxValue;
        }

        var contacts = new List<DateTimeOffset>(Configuration.Voters.Count);
        foreach (var voter in Configuration.Voters)
        {
            if (voter != Self)
            {
                contacts.Add(_followerContacts.TryGetValue(voter, out var contact) ? contact : DateTimeOffset.MinValue);
            }
        }

        if (contacts.Count < needed)
        {
            return DateTimeOffset.MinValue;
        }

        contacts.Sort();
        return contacts[^needed] + _timing.ElectionTimeoutMin;
    }

    private void StepDownForLostQuorum(DateTimeOffset now)
    {
        // Same term and vote: nothing to persist. The election timer starts afresh.
        BecomeFollower(CurrentTerm, leader: null, now);
        _followerContacts.Clear();
    }
}
