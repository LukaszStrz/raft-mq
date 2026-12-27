using System.Collections.Immutable;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Log replication and commit (Raft paper §5.3 and §5.4.2). The leader appends a no-op when it
/// takes office, replicates in batches of at most <see cref="RaftReplicationOptions.MaxBatchBytes"/>
/// with up to <see cref="RaftReplicationOptions.MaxInflightAppends"/> batches in flight per follower,
/// and commits an index only when a majority of voters hold it and its entry is from the current
/// term. A follower checks that its log matches at the previous index, truncates conflicting
/// entries and answers with a hint that lets the leader skip a whole term per round trip.
/// </content>
internal sealed partial class RaftStateMachine
{
    private readonly Dictionary<NodeId, FollowerProgress> _progress = [];
    private readonly List<LogEntry> _pendingAppend = [];
    private long? _pendingTruncateFrom;
    private long _persistedIndex;

    /// <summary>
    /// Gets the node's log.
    /// </summary>
    public RaftLog Log => _log;

    /// <summary>
    /// Gets the highest index known to be committed. It starts at the snapshot's last index (or 0)
    /// after a restart and is not persisted.
    /// </summary>
    public long CommitIndex { get; private set; }

    /// <summary>
    /// Gets the leader's progress for <paramref name="member"/>, or <see langword="null"/> if this
    /// node is not the leader or <paramref name="member"/> is not a member.
    /// </summary>
    internal FollowerProgress? ProgressOf(NodeId member) => _progress.GetValueOrDefault(member);

    private void HandlePropose(Propose propose, DateTimeOffset now)
    {
        if (propose.Kind is LogEntryKind.NoOp or LogEntryKind.Dissolve || !Enum.IsDefined(propose.Kind))
        {
            throw new ArgumentException("Only the engine appends no-op and dissolve entries.", nameof(propose));
        }

        if (LogEntrySize.Overhead + LogEntrySize.PayloadBound(propose.Payload.Length) > _replication.MaxBatchBytes)
        {
            throw new ArgumentException(
                $"The payload of {propose.Payload.Length} bytes does not fit in one batch of {_replication.MaxBatchBytes} bytes.",
                nameof(propose));
        }

        // A leader handing over leadership takes no new work (dissertation §3.10), and one that
        // decides whether to dissolve its cluster takes no new commands until it knows.
        if (Role != RaftRole.Leader || _transferTarget is not null
            || (propose.Kind == LogEntryKind.Command && HasUncommittedDissolve))
        {
            return;
        }

        AppendAsLeader(propose.Kind, propose.Payload, now);
        foreach (var (member, progress) in _progress)
        {
            SendAppend(member, progress);
        }
    }

    private void HandleLogPersisted(LogPersisted persisted)
    {
        // A report about entries truncated (and maybe rewritten) since is stale: the term differs.
        if (persisted.Index <= _persistedIndex || _log.TermAt(persisted.Index) != persisted.Term)
        {
            return;
        }

        _persistedIndex = persisted.Index;
        AdvanceCommit();
    }

    /// <summary>
    /// Starts replication for a new leader: every other member is probed from just past the
    /// leader's log, and the leader appends a no-op of its term, which is what lets it commit the
    /// entries of earlier terms (§5.4.2) and tells it its commit index is current.
    /// </summary>
    private void StartReplication(DateTimeOffset now)
    {
        _progress.Clear();
        var next = _log.LastIndex + 1;
        foreach (var member in Configuration.Voters.Union(Configuration.Learners))
        {
            if (member != Self)
            {
                _progress[member] = new FollowerProgress(next);
            }
        }

        AppendAsLeader(LogEntryKind.NoOp, ReadOnlyMemory<byte>.Empty, now);
    }

    private void AppendAsLeader(LogEntryKind kind, ReadOnlyMemory<byte> payload, DateTimeOffset now)
    {
        // Stamps never go backwards along the log, even when this leader's clock is behind the
        // previous leader's.
        var stamp = _log.LastTimestamp is { } last && last > now ? last : now;
        var entry = new LogEntry(_log.LastIndex + 1, CurrentTerm, kind, stamp, payload);
        _log.Append(entry);
        _pendingAppend.Add(entry);
        OnEntryAppended(entry);
    }

    /// <summary>
    /// Sends what <paramref name="progress"/> allows: one probe, or batches until the pipeline is
    /// full or the follower has everything.
    /// </summary>
    /// <returns>Whether anything was sent.</returns>
    private bool SendAppend(NodeId member, FollowerProgress progress)
    {
        if (progress.Snapshot is not null)
        {
            return RequestChunk(member, progress);
        }

        if (progress.Probing)
        {
            return !progress.ProbeSent && SendBatch(member, progress);
        }

        var sent = false;
        while (progress.Snapshot is null
            && progress.InflightCount < _replication.MaxInflightAppends
            && progress.NextIndex <= _log.LastIndex
            && SendBatch(member, progress))
        {
            sent = true;
        }

        return sent;
    }

    private bool SendBatch(NodeId member, FollowerProgress progress)
    {
        // Entries below the log's first index are in the snapshot: send the snapshot instead.
        var next = progress.NextIndex;
        if (next < _log.FirstIndex)
        {
            return StartSnapshotTransfer(member, progress);
        }

        var prev = next - 1;
        var entries = next <= _log.LastIndex ? _log.Slice(next, _replication.MaxBatchBytes) : [];
        Send(member, new AppendEntries(prev, _log.TermAt(prev)!.Value, entries, CommitIndex) { ReadRound = _readRound });
        progress.Sent(prev + entries.Length);
        return true;
    }

    /// <summary>
    /// The leader's heartbeat round: every member gets at least one AppendEntries. Requests that
    /// stayed unanswered for a whole round without the match index moving are taken as lost and
    /// sent again.
    /// </summary>
    private void SendHeartbeats(DateTimeOffset now)
    {
        _heartbeatDue = now + _timing.HeartbeatInterval;
        foreach (var (member, progress) in _progress)
        {
            progress.CheckForLoss();
            if (!SendAppend(member, progress))
            {
                // Nothing new to send, or the pipeline is full: a bare heartbeat at the match
                // index, which the follower holds, so it succeeds without disturbing the pipeline.
                var prev = Math.Max(progress.MatchIndex, _log.BaseIndex);
                if (_log.TermAt(prev) is { } prevTerm)
                {
                    Send(member, new AppendEntries(prev, prevTerm, [], CommitIndex) { ReadRound = _readRound });
                }
            }

            progress.EndRound();
        }

        ResendTimeoutNow();
    }

    private void HandleAppendEntriesResult(NodeId member, long term, AppendEntriesResult result, DateTimeOffset now)
    {
        if (Role != RaftRole.Leader || term != CurrentTerm || !_progress.TryGetValue(member, out var progress))
        {
            return;
        }

        if (result.Success)
        {
            // The follower reports its match itself, because answers may arrive reordered or twice.
            // A value past the leader's log is corrupt; ignore it.
            if (result.MatchIndex < 0 || result.MatchIndex > _log.LastIndex)
            {
                return;
            }

            progress.Succeeded(result.MatchIndex, now);
            AdvanceCommit();
            if (member == _transferTarget)
            {
                SendTimeoutNowIfCaughtUp();
            }
        }
        else if (progress.Snapshot is null)
        {
            progress.Probe(NextIndexAfterRejection(result));
        }
        else
        {
            // A heartbeat during a snapshot transfer fails until the snapshot is installed.
            return;
        }

        SendAppend(member, progress);
        progress.EndCatchUpIfSent(CommitIndex);
    }

    /// <summary>
    /// Uses a follower's conflict hint: if the leader holds entries of the conflicting term, it
    /// retries just past its last one; otherwise it retries from the first index of that term in
    /// the follower's log (or the follower's log end when it is too short).
    /// </summary>
    private long NextIndexAfterRejection(AppendEntriesResult result)
    {
        var next = result.ConflictTerm > 0 && _log.LastIndexOfTerm(result.ConflictTerm) is { } last
            ? last + 1
            : result.ConflictIndex;
        return Math.Clamp(next, 1, _log.LastIndex + 1);
    }

    /// <summary>
    /// §5.3 and §5.4.2: the commit index moves to the highest index a majority of voters hold, but
    /// only if that entry is from the current term. Entries of earlier terms commit with it,
    /// never by being counted themselves (Figure 8). The leader counts its own log only as far as
    /// it is durable, and only while it is a voter.
    /// </summary>
    private void AdvanceCommit()
    {
        if (Role != RaftRole.Leader)
        {
            return;
        }

        var majority = MajorityValue(voter => voter == Self ? _persistedIndex : _progress.GetValueOrDefault(voter)?.MatchIndex ?? 0);
        if (majority > CommitIndex && _log.TermAt(majority) == CurrentTerm)
        {
            CommitIndex = majority;
        }
    }

    /// <summary>
    /// The follower side of AppendEntries, once the sender is accepted as this term's leader.
    /// </summary>
    /// <returns>The answer, or <see langword="null"/> to drop a malformed request without one.</returns>
    private AppendEntriesResult? AcceptEntries(long term, AppendEntries request)
    {
        var prev = request.PrevLogIndex;
        var prevTerm = request.PrevLogTerm;
        var entries = request.Entries;
        if (prev < 0 || prevTerm < 0 || prevTerm > term || !AreWellFormed(prev, prevTerm, term, entries))
        {
            return null;
        }

        // Entries up to the snapshot are committed, so they match the leader's log: skip them.
        if (prev < _log.BaseIndex)
        {
            var skip = (int)Math.Min(_log.BaseIndex - prev, entries.Length);
            if (skip < entries.Length || prev + skip == _log.BaseIndex)
            {
                entries = entries[skip..];
                prev = _log.BaseIndex;
                prevTerm = _log.BaseTerm;
            }
            else
            {
                return new AppendEntriesResult(Success: true, MatchIndex: prev + entries.Length, ConflictIndex: 0, ConflictTerm: 0);
            }
        }

        // §5.3 consistency check, with the hint of §5.3's closing note.
        if (prev > _log.LastIndex)
        {
            return new AppendEntriesResult(Success: false, MatchIndex: 0, ConflictIndex: _log.LastIndex + 1, ConflictTerm: 0);
        }

        var ownTerm = _log.TermAt(prev)!.Value;
        if (ownTerm != prevTerm)
        {
            return new AppendEntriesResult(Success: false, MatchIndex: 0, ConflictIndex: _log.FirstIndexOfTermAt(prev), ConflictTerm: ownTerm);
        }

        // Skip entries already held; truncate at the first conflict and append the rest. A
        // committed entry never conflicts with a real leader, so a request that says otherwise
        // is dropped before anything changes.
        var firstNew = 0;
        while (firstNew < entries.Length
            && entries[firstNew].Index <= _log.LastIndex
            && _log.TermAt(entries[firstNew].Index) == entries[firstNew].Term)
        {
            firstNew++;
        }

        if (firstNew < entries.Length)
        {
            var index = entries[firstNew].Index;
            if (index <= _log.LastIndex)
            {
                if (index <= CommitIndex)
                {
                    return null;
                }

                TruncateLog(index);
            }

            for (var i = firstNew; i < entries.Length; i++)
            {
                _log.Append(entries[i]);
                _pendingAppend.Add(entries[i]);
                OnEntryAppended(entries[i]);
            }
        }

        var lastNew = prev + entries.Length;
        var commit = Math.Min(request.LeaderCommit, lastNew);
        if (commit > CommitIndex)
        {
            CommitIndex = commit;
        }

        return new AppendEntriesResult(Success: true, MatchIndex: lastNew, ConflictIndex: 0, ConflictTerm: 0);
    }

    private static bool AreWellFormed(long prev, long prevTerm, long term, ImmutableArray<LogEntry> entries)
    {
        var lastTerm = prevTerm;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry is null || entry.Index != prev + 1 + i || entry.Term < lastTerm || entry.Term > term
                || (entry.Kind == LogEntryKind.Configuration && !ConfigurationPayload.TryDecode(entry.Payload.Span, out _)))
            {
                return false;
            }

            lastTerm = entry.Term;
        }

        return true;
    }

    private void TruncateLog(long index)
    {
        _log.TruncateFrom(index);
        _persistedIndex = Math.Min(_persistedIndex, index - 1);
        OnLogTruncated(index);

        // Entries appended in this same step are not in storage yet: drop them from the write
        // instead of truncating storage.
        if (_pendingAppend.Count > 0 && index >= _pendingAppend[0].Index)
        {
            _pendingAppend.RemoveAll(e => e.Index >= index);
            return;
        }

        _pendingAppend.Clear();
        _pendingTruncateFrom = Math.Min(_pendingTruncateFrom ?? index, index);
    }

    private LogWrite? TakeLogWrite()
    {
        if (_pendingTruncateFrom is null && _pendingAppend.Count == 0)
        {
            return null;
        }

        var write = new LogWrite(_pendingTruncateFrom, [.. _pendingAppend]);
        _pendingAppend.Clear();
        _pendingTruncateFrom = null;
        return write;
    }
}
