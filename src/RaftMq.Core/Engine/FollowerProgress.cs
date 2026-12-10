namespace RaftMq.Engine;

/// <summary>
/// What a leader knows about one follower's or learner's log (Raft paper Figure 2: nextIndex and
/// matchIndex), plus the pipelining state.
/// </summary>
/// <remarks>
/// A follower starts in probe mode: the leader sends one <c>AppendEntries</c> at a time and moves
/// <see cref="NextIndex"/> back on each rejection until the logs match. After the first success it
/// switches to pipelining, sending up to <c>MaxInflightAppends</c> batches without waiting. A
/// rejection returns it to probe mode. So does a whole heartbeat interval in which requests were
/// unanswered and the match index did not move: the leader then takes them as lost and sends again
/// from <see cref="MatchIndex"/> + 1.
/// </remarks>
internal sealed class FollowerProgress
{
    private readonly Queue<long> _inflight = new();
    private long _matchAtLastRound = -1;
    private bool _awaitingAtLastRound;

    /// <summary>
    /// Creates the progress of a follower when a leader takes office.
    /// </summary>
    /// <param name="nextIndex">The leader's last index plus one, before its election no-op.</param>
    public FollowerProgress(long nextIndex)
    {
        NextIndex = nextIndex;
        Probing = true;
    }

    /// <summary>
    /// Gets or sets the index of the next entry to send.
    /// </summary>
    public long NextIndex { get; set; }

    /// <summary>
    /// Gets or sets the highest index known to match the leader's log.
    /// </summary>
    public long MatchIndex { get; set; }

    /// <summary>
    /// Gets a value indicating whether the leader is still looking for the point where the logs match.
    /// </summary>
    public bool Probing { get; private set; }

    /// <summary>
    /// Gets a value indicating whether a probe is unanswered.
    /// </summary>
    public bool ProbeSent { get; private set; }

    /// <summary>
    /// Gets the number of unanswered batches while pipelining.
    /// </summary>
    public int InflightCount => _inflight.Count;

    /// <summary>
    /// Gets a value indicating whether anything sent is still unanswered.
    /// </summary>
    public bool AwaitingAnswer => ProbeSent || _inflight.Count > 0;

    /// <summary>
    /// Records a sent batch that ends at <paramref name="lastIndex"/>.
    /// </summary>
    public void Sent(long lastIndex)
    {
        if (Probing)
        {
            ProbeSent = true;
            return;
        }

        _inflight.Enqueue(lastIndex);
        NextIndex = lastIndex + 1;
    }

    /// <summary>
    /// Records a success up to <paramref name="matchIndex"/>. A success at or past the probed
    /// position confirms where the logs match and switches to pipelining; a heartbeat's success at
    /// the old match index does not.
    /// </summary>
    public void Succeeded(long matchIndex)
    {
        MatchIndex = Math.Max(MatchIndex, matchIndex);
        while (_inflight.TryPeek(out var last) && last <= MatchIndex)
        {
            _inflight.Dequeue();
        }

        if (Probing && matchIndex >= NextIndex - 1)
        {
            Probing = false;
            ProbeSent = false;
        }

        NextIndex = Math.Max(NextIndex, MatchIndex + 1);
    }

    /// <summary>
    /// Called once per heartbeat round, before sending: if requests were unanswered for the whole
    /// interval since the last round and the match index did not move, takes them as lost and
    /// returns to probe mode, so they are sent again.
    /// </summary>
    public void CheckForLoss()
    {
        if (AwaitingAnswer && _awaitingAtLastRound && MatchIndex == _matchAtLastRound)
        {
            Probe(Probing ? NextIndex : MatchIndex + 1);
        }
    }

    /// <summary>
    /// Called once per heartbeat round, after sending, to remember what was outstanding.
    /// </summary>
    public void EndRound()
    {
        _awaitingAtLastRound = AwaitingAnswer;
        _matchAtLastRound = MatchIndex;
    }

    /// <summary>
    /// Returns to probe mode from <paramref name="nextIndex"/>, but never at or below
    /// <see cref="MatchIndex"/>.
    /// </summary>
    public void Probe(long nextIndex)
    {
        NextIndex = Math.Max(nextIndex, MatchIndex + 1);
        Probing = true;
        ProbeSent = false;
        _inflight.Clear();
    }
}
