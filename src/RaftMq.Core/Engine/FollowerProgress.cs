using RaftMq.Storage;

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
/// <para>
/// A follower that needs entries the leader has compacted gets the snapshot instead, one chunk at
/// a time: <see cref="Snapshot"/> is set until the follower reports it installed. A chunk without
/// an answer for a whole heartbeat round is sent again from <see cref="SnapshotOffset"/>.
/// </para>
/// <para>
/// <see cref="CatchingUp"/> covers the transfer and the entries after the snapshot: until the
/// leader has sent those too, a newer snapshot would compact them and start the transfer over.
/// </para>
/// </remarks>
internal sealed class FollowerProgress
{
    private readonly Queue<long> _inflight = new();
    private long _matchAtLastRound = -1;
    private long _offsetAtLastRound = -1;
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
    /// Gets the snapshot being sent, or <see langword="null"/> when the follower gets entries.
    /// </summary>
    public SnapshotMetadata? Snapshot { get; private set; }

    /// <summary>
    /// Gets the offset of the next snapshot chunk to send.
    /// </summary>
    public long SnapshotOffset { get; private set; }

    /// <summary>
    /// Gets a value indicating whether a snapshot chunk is unanswered.
    /// </summary>
    public bool ChunkSent { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the follower was sent a snapshot and has not been sent every
    /// committed entry after it yet.
    /// </summary>
    public bool CatchingUp { get; private set; }

    /// <summary>
    /// Gets when the follower last got further while <see cref="CatchingUp"/>, or
    /// <see langword="null"/> if it has not. A transfer that starts over keeps it, so starting one
    /// for a follower that does not answer never counts as progress.
    /// </summary>
    public DateTimeOffset? LastProgress { get; private set; }

    /// <summary>
    /// Gets a value indicating whether anything sent is still unanswered.
    /// </summary>
    public bool AwaitingAnswer => ProbeSent || ChunkSent || _inflight.Count > 0;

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
    public void Succeeded(long matchIndex, DateTimeOffset now)
    {
        if (CatchingUp && matchIndex > MatchIndex)
        {
            LastProgress = now;
        }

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
        if (Snapshot is not null)
        {
            if (ChunkSent && _awaitingAtLastRound && SnapshotOffset == _offsetAtLastRound)
            {
                ChunkSent = false;
            }

            return;
        }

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
        _offsetAtLastRound = SnapshotOffset;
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
        Snapshot = null;
        ChunkSent = false;
    }

    /// <summary>
    /// Starts sending <paramref name="snapshot"/> from its first byte, instead of entries.
    /// </summary>
    public void StartSnapshot(SnapshotMetadata snapshot)
    {
        Snapshot = snapshot;
        SnapshotOffset = 0;
        CatchingUp = true;
        ChunkSent = false;
        ProbeSent = false;
        _inflight.Clear();
        _awaitingAtLastRound = false;
    }

    /// <summary>
    /// Records a sent snapshot chunk.
    /// </summary>
    public void ChunkRequested() => ChunkSent = true;

    /// <summary>
    /// Records the follower's answer to a chunk: it expects <paramref name="nextOffset"/> next.
    /// </summary>
    public void ChunkAnswered(long nextOffset, DateTimeOffset now)
    {
        if (nextOffset > SnapshotOffset)
        {
            LastProgress = now;
        }

        SnapshotOffset = nextOffset;
        ChunkSent = false;
    }

    /// <summary>
    /// Records that the follower holds everything up to <paramref name="lastIncludedIndex"/>, the
    /// end of the snapshot it installed, and goes back to sending entries after it.
    /// </summary>
    public void SnapshotInstalled(long lastIncludedIndex, DateTimeOffset now)
    {
        LastProgress = now;
        Snapshot = null;
        ChunkSent = false;
        SnapshotOffset = 0;
        MatchIndex = Math.Max(MatchIndex, lastIncludedIndex);
        NextIndex = MatchIndex + 1;
        Probing = false;
        ProbeSent = false;
        _inflight.Clear();
    }

    /// <summary>
    /// Ends <see cref="CatchingUp"/> once every entry up to <paramref name="commitIndex"/> was sent.
    /// </summary>
    public void EndCatchUpIfSent(long commitIndex)
    {
        if (CatchingUp && Snapshot is null && !Probing && NextIndex > commitIndex)
        {
            CatchingUp = false;
            LastProgress = null;
        }
    }
}
