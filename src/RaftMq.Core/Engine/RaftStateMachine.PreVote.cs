using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// PreVote (dissertation §9.6): before a node increments its term it asks the voters whether they
/// would vote for it in the next term. A node that was partitioned away therefore cannot raise the
/// cluster's term when it returns, because the voters that still hear from the leader say no.
/// </content>
internal sealed partial class RaftStateMachine
{
    private readonly HashSet<NodeId> _preVotesGranted = [];

    /// <summary>
    /// Gets whether this node heard from a leader of its term less than the shortest election
    /// timeout ago, or is the leader. Such a node believes the leader is alive, so it refuses
    /// PreVotes: no voter could have timed out on that leader yet.
    /// </summary>
    private bool HasLiveLeader(DateTimeOffset now) =>
        Role == RaftRole.Leader
        || (Leader is not null && now - _leaderContact < _timing.ElectionTimeoutMin);

    private void StartPreVote(DateTimeOffset now)
    {
        ResetElectionDeadline(now);
        if (!CanCampaign)
        {
            return;
        }

        // The next term would overflow. See StartElection.
        if (CurrentTerm == long.MaxValue)
        {
            return;
        }

        // The term and vote stay as they are, so nothing is persisted.
        Role = RaftRole.PreCandidate;
        Leader = null;
        _votesGranted.Clear();
        _preVotesGranted.Clear();
        if (Configuration.IsVoter(Self))
        {
            _preVotesGranted.Add(Self);
        }

        if (_preVotesGranted.Count >= Quorum)
        {
            StartElection(now);
            return;
        }

        var nextTerm = CurrentTerm + 1;
        var request = new RequestVote(_log.LastIndex, _log.LastTerm, PreVote: true, LeadershipTransfer: false);
        foreach (var voter in Configuration.Voters)
        {
            if (voter != Self)
            {
                Send(voter, nextTerm, request);
            }
        }
    }

    private void HandlePreVoteRequest(NodeId candidate, long term, RequestVote request, DateTimeOffset now)
    {
        // Grant only for a term above ours, to a log at least as up to date as ours, and only when
        // this node no longer hears from a leader. Our own vote in the current term does not
        // matter: the PreVote is for the next term. Nothing here changes the term, vote or timer.
        var granted = term > CurrentTerm
            && !HasLiveLeader(now)
            && IsUpToDate(request.LastLogIndex, request.LastLogTerm);

        // A grant echoes the requested term so the pre-candidate can match it to its round; a
        // refusal carries our current term so a pre-candidate that is behind catches up.
        Send(candidate, granted ? term : CurrentTerm, new RequestVoteResult(granted, PreVote: true));
    }

    private void HandlePreVoteGranted(NodeId voter, long term, DateTimeOffset now)
    {
        if (Role != RaftRole.PreCandidate || CurrentTerm == long.MaxValue || term != CurrentTerm + 1 || !Configuration.IsVoter(voter))
        {
            return;
        }

        _preVotesGranted.Add(voter);
        if (_preVotesGranted.Count >= Quorum)
        {
            _preVotesGranted.Clear();
            StartElection(now);
        }
    }
}
