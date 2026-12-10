using System.Collections.Immutable;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Linearizable reads with ReadIndex (dissertation §6.4). The leader takes its commit index as the
/// read index, but only once it has committed an entry of its own term (its no-op), so the index
/// covers every entry committed before. It then confirms that it is still the leader: it starts a
/// read round, sends every voter an <see cref="AppendEntries"/> carrying the round, and answers
/// once a majority of voters (itself included) echoed that round or a later one. Answers to
/// requests sent before the read arrived do not count, because the voter may have moved to a new
/// leader since. A follower or learner asks the leader with <see cref="ReadIndex"/> and gets the
/// index in a <see cref="ReadIndexResult"/>. The caller then waits until its node has applied up to
/// the index. There is no lease: no step depends on clocks.
/// </content>
internal sealed partial class RaftStateMachine
{
    private readonly List<ReadResult> _readResults = [];

    // Leader: reads waiting for the first commit of the term, and reads waiting for their round.
    private readonly List<PendingRead> _readsAwaitingTermCommit = [];
    private readonly List<PendingRead> _readsAwaitingQuorum = [];
    private readonly Dictionary<NodeId, long> _readRoundAcks = [];
    private long _readRound;
    private bool _readRoundRequested;

    // Follower or learner: reads sent to the leader, by request id.
    private readonly Dictionary<Guid, ForwardedRead> _forwardedReads = [];

    /// <summary>
    /// Gets the leader's current read round: the round its <see cref="AppendEntries"/> carry.
    /// </summary>
    internal long ReadRound => _readRound;

    /// <summary>
    /// Gets whether the leader has committed an entry of its current term, which it needs before
    /// its commit index is a valid read index.
    /// </summary>
    private bool HasCommittedInTerm => _log.TermAt(CommitIndex) == CurrentTerm;

    private DateTimeOffset ForwardedReadDeadline()
    {
        var earliest = DateTimeOffset.MaxValue;
        foreach (var read in _forwardedReads.Values)
        {
            earliest = Min(earliest, read.ResendAt);
        }

        return earliest;
    }

    private void HandleReadRequest(ReadRequest request, DateTimeOffset now)
    {
        if (Role == RaftRole.Leader)
        {
            AcceptRead(new PendingRead(request.RequestId, From: null, Index: 0, Round: 0));
            return;
        }

        if (Leader is not { } leader)
        {
            _readResults.Add(new ReadResult(request.RequestId, null));
            return;
        }

        _forwardedReads[request.RequestId] = new ForwardedRead(leader, now + _timing.ElectionTimeoutMax);
        Send(leader, new ReadIndex(request.RequestId));
    }

    private void HandleReadIndex(NodeId from, long term, ReadIndex request)
    {
        // A stale sender learns the term from the answer; a node that does not lead cannot answer.
        if (Role != RaftRole.Leader || term < CurrentTerm)
        {
            Send(from, new ReadIndexResult(request.RequestId, Success: false, CommitIndex: 0));
            return;
        }

        AcceptRead(new PendingRead(request.RequestId, from, Index: 0, Round: 0));
    }

    private void HandleReadIndexResult(NodeId from, ReadIndexResult result)
    {
        if (!_forwardedReads.TryGetValue(result.RequestId, out var read) || read.Leader != from)
        {
            return;
        }

        _forwardedReads.Remove(result.RequestId);
        var index = result.Success && result.CommitIndex >= 0 ? result.CommitIndex : (long?)null;
        _readResults.Add(new ReadResult(result.RequestId, index));
    }

    private void AcceptRead(PendingRead read)
    {
        if (HasCommittedInTerm)
        {
            StartRead(read);
        }
        else
        {
            _readsAwaitingTermCommit.Add(read);
        }
    }

    /// <summary>
    /// Fixes the read index at the commit index and asks for the next read round, unless the
    /// leader is a majority by itself.
    /// </summary>
    private void StartRead(PendingRead read)
    {
        if (Configuration.IsVoter(Self) && Quorum == 1)
        {
            CompleteRead(read with { Index = CommitIndex });
            return;
        }

        _readsAwaitingQuorum.Add(read with { Index = CommitIndex, Round = _readRound + 1 });
        _readRoundRequested = true;
    }

    private void CompleteRead(PendingRead read)
    {
        if (read.From is { } from)
        {
            Send(from, new ReadIndexResult(read.RequestId, Success: true, read.Index));
        }
        else
        {
            _readResults.Add(new ReadResult(read.RequestId, read.Index));
        }
    }

    private void FailRead(Guid requestId, NodeId? from)
    {
        if (from is { } to)
        {
            Send(to, new ReadIndexResult(requestId, Success: false, CommitIndex: 0));
        }
        else
        {
            _readResults.Add(new ReadResult(requestId, null));
        }
    }

    /// <summary>
    /// Records the read round a voter echoed as this term's follower, and completes the reads whose
    /// round a majority has now confirmed.
    /// </summary>
    private void RecordReadRoundAck(NodeId member, long term, AppendEntriesResult result)
    {
        if (Role != RaftRole.Leader || term != CurrentTerm || !Configuration.IsVoter(member) || member == Self)
        {
            return;
        }

        // A round past the leader's own is corrupt.
        if (result.ReadRound <= 0 || result.ReadRound > _readRound)
        {
            return;
        }

        if (_readRoundAcks.GetValueOrDefault(member) < result.ReadRound)
        {
            _readRoundAcks[member] = result.ReadRound;
            ConfirmReads();
        }
    }

    private void ConfirmReads()
    {
        if (_readsAwaitingQuorum.Count == 0 || !Configuration.IsVoter(Self))
        {
            return;
        }

        // The leader holds every round it started; the confirmed round is the highest that a
        // majority of voters, the leader included, has echoed.
        var rounds = new List<long>(Configuration.Voters.Count);
        foreach (var voter in Configuration.Voters)
        {
            rounds.Add(voter == Self ? _readRound : _readRoundAcks.GetValueOrDefault(voter));
        }

        rounds.Sort();
        var confirmed = rounds[^Quorum];
        var done = 0;
        while (done < _readsAwaitingQuorum.Count && _readsAwaitingQuorum[done].Round <= confirmed)
        {
            CompleteRead(_readsAwaitingQuorum[done]);
            done++;
        }

        _readsAwaitingQuorum.RemoveRange(0, done);
    }

    /// <summary>
    /// The end of every step: starts the reads that waited for the term's first commit, sends one
    /// read round for every read started in the step, resends forwarded reads whose answer is
    /// overdue, and fails forwarded reads whose leader is gone.
    /// </summary>
    private void FinishReads(DateTimeOffset now)
    {
        if (Role == RaftRole.Leader && _readsAwaitingTermCommit.Count > 0 && HasCommittedInTerm)
        {
            foreach (var read in _readsAwaitingTermCommit)
            {
                StartRead(read);
            }

            _readsAwaitingTermCommit.Clear();
        }

        if (_readRoundRequested)
        {
            _readRoundRequested = false;
            _readRound++;
            SendReadRound();
        }

        if (_forwardedReads.Count == 0)
        {
            return;
        }

        foreach (var (requestId, read) in _forwardedReads.ToList())
        {
            if (Leader != read.Leader)
            {
                _forwardedReads.Remove(requestId);
                _readResults.Add(new ReadResult(requestId, null));
            }
            else if (now >= read.ResendAt)
            {
                // The request or its answer may be lost; the leader answers a repeat like the first.
                _forwardedReads[requestId] = read with { ResendAt = now + _timing.ElectionTimeoutMax };
                Send(read.Leader, new ReadIndex(requestId));
            }
        }
    }

    /// <summary>
    /// Sends every other voter a bare heartbeat of the current read round, at its match index so
    /// that it succeeds without disturbing replication.
    /// </summary>
    private void SendReadRound()
    {
        foreach (var (member, progress) in _progress)
        {
            if (!Configuration.IsVoter(member))
            {
                continue;
            }

            var prev = Math.Max(progress.MatchIndex, _log.BaseIndex);
            if (_log.TermAt(prev) is { } prevTerm)
            {
                Send(member, new AppendEntries(prev, prevTerm, [], CommitIndex) { ReadRound = _readRound });
            }
        }
    }

    /// <summary>
    /// Fails every read the leader holds, when it stops leading.
    /// </summary>
    private void FailLeaderReads()
    {
        foreach (var read in _readsAwaitingTermCommit)
        {
            FailRead(read.RequestId, read.From);
        }

        foreach (var read in _readsAwaitingQuorum)
        {
            FailRead(read.RequestId, read.From);
        }

        _readsAwaitingTermCommit.Clear();
        _readsAwaitingQuorum.Clear();
        _readRoundAcks.Clear();
        _readRoundRequested = false;
    }

    private ImmutableArray<ReadResult> TakeReadResults()
    {
        if (_readResults.Count == 0)
        {
            return [];
        }

        var results = _readResults.ToImmutableArray();
        _readResults.Clear();
        return results;
    }

    /// <param name="RequestId">The read's id.</param>
    /// <param name="From">The follower that asked, or <see langword="null"/> for this node's own read.</param>
    /// <param name="Index">The read index, once the read started.</param>
    /// <param name="Round">The read round that confirms it, once the read started.</param>
    private readonly record struct PendingRead(Guid RequestId, NodeId? From, long Index, long Round);

    /// <param name="Leader">The leader asked.</param>
    /// <param name="ResendAt">When to ask again if no answer came.</param>
    private readonly record struct ForwardedRead(NodeId Leader, DateTimeOffset ResendAt);
}
