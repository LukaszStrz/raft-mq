using System.Buffers;
using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <content>
/// Snapshots and log compaction (Raft paper §7). The applier takes snapshots; once one is stored,
/// <see cref="CompactLog"/> drops the entries it covers. A follower that needs a compacted entry
/// gets the snapshot instead, in chunks of at most
/// <see cref="RaftReplicationOptions.SnapshotChunkBytes"/>, one unanswered chunk at a time. The
/// follower assembles the chunks of one leader, term and snapshot, and installs the snapshot when
/// the last one arrives: it keeps its log after the snapshot if it holds the snapshot's last entry,
/// otherwise it discards the log.
/// <para>
/// A newer snapshot on the leader starts a transfer over, so the leader asks its applier to put
/// snapshots off while a follower gets one (<see cref="HoldsSnapshots"/>).
/// </para>
/// </content>
internal sealed partial class RaftStateMachine
{
    private readonly List<SnapshotChunkRequest> _chunkRequests = [];
    private SnapshotMetadata? _snapshot;
    private IncomingSnapshot? _incoming;
    private SnapshotInstall? _install;

    /// <summary>
    /// Gets what the node's latest snapshot covers, or <see langword="null"/> without one.
    /// </summary>
    public SnapshotMetadata? Snapshot => _snapshot;

    /// <summary>
    /// Gets whether this node leads and a follower is getting its snapshot, or the entries after
    /// it, and got further within the last <see cref="RaftTimingOptions.SnapshotHoldTimeout"/>.
    /// A new snapshot now would replace the one being sent and compact the entries that follow it,
    /// so the follower would have to start over.
    /// </summary>
    public bool HoldsSnapshots(DateTimeOffset now)
    {
        if (Role != RaftRole.Leader)
        {
            return false;
        }

        foreach (var progress in _progress.Values)
        {
            if (progress.CatchingUp && progress.LastProgress is { } last && now - last < _timing.SnapshotHoldTimeout)
            {
                return true;
            }
        }

        return false;
    }

    private void HandleCompactLog(CompactLog compact)
    {
        var snapshot = compact.Snapshot;
        var index = snapshot.LastIncludedIndex;
        if (index <= _log.BaseIndex || index > CommitIndex || _log.TermAt(index) != snapshot.LastIncludedTerm)
        {
            return;
        }

        var configuration = ConfigurationAt(index);
        _log.CompactTo(index);
        OnLogRebased(configuration);
        _snapshot = snapshot;
    }

    /// <summary>
    /// Starts sending the snapshot to a follower that needs entries the log no longer holds.
    /// </summary>
    /// <returns>Whether a chunk was requested.</returns>
    private bool StartSnapshotTransfer(NodeId member, FollowerProgress progress)
    {
        if (_snapshot is null)
        {
            return false;
        }

        progress.StartSnapshot(_snapshot);
        return RequestChunk(member, progress);
    }

    /// <summary>
    /// Requests the next chunk for a follower that is getting the snapshot, unless one is
    /// unanswered. A follower still getting an older snapshot starts over with the latest one.
    /// </summary>
    private bool RequestChunk(NodeId member, FollowerProgress progress)
    {
        if (_snapshot is not null && progress.Snapshot!.LastIncludedIndex != _snapshot.LastIncludedIndex)
        {
            progress.StartSnapshot(_snapshot);
        }

        if (progress.ChunkSent)
        {
            return false;
        }

        _chunkRequests.Add(new SnapshotChunkRequest(member, CurrentTerm, progress.Snapshot!, progress.SnapshotOffset));
        progress.ChunkRequested();
        return true;
    }

    private void HandleInstallSnapshotResult(NodeId member, long term, InstallSnapshotResult result, DateTimeOffset now)
    {
        if (Role != RaftRole.Leader
            || term != CurrentTerm
            || !_progress.TryGetValue(member, out var progress)
            || progress.Snapshot is not { } sending
            || result.LastIncludedIndex != sending.LastIncludedIndex
            || result.NextOffset < 0)
        {
            return;
        }

        if (result.Done)
        {
            progress.SnapshotInstalled(sending.LastIncludedIndex, now);
            AdvanceCommit();
            if (member == _transferTarget)
            {
                SendTimeoutNowIfCaughtUp();
            }
        }
        else
        {
            progress.ChunkAnswered(result.NextOffset, now);
        }

        SendAppend(member, progress);
        progress.EndCatchUpIfSent(CommitIndex);
    }

    private void HandleInstallSnapshot(NodeId leader, long term, InstallSnapshot request, DateTimeOffset now)
    {
        // §5.1: reject a stale leader, so it learns the current term and steps down.
        if (term < CurrentTerm)
        {
            Send(leader, new InstallSnapshotResult(request.LastIncludedIndex, 0, Done: false));
            return;
        }

        if (Role == RaftRole.Leader)
        {
            return;
        }

        if (Role is RaftRole.Candidate or RaftRole.PreCandidate || Leader != leader)
        {
            BecomeFollower(term, leader, now);
        }

        _leaderContact = now;
        ResetElectionDeadline(now);

        var index = request.LastIncludedIndex;
        if (index < 1
            || request.LastIncludedTerm < 1
            || request.LastIncludedTerm > term
            || request.Offset < 0
            || request.Configuration is null)
        {
            return;
        }

        // A committed prefix matches the leader's log: the node needs nothing up to it.
        if (index <= CommitIndex)
        {
            _incoming = null;
            Send(leader, new InstallSnapshotResult(index, request.Offset + request.Data.Length, Done: true));
            return;
        }

        // Chunks of one snapshot from one leader only: another leader's snapshot at the same index
        // holds the same state but need not have the same bytes.
        if (_incoming is not { } incoming
            || incoming.Leader != leader
            || incoming.Term != term
            || incoming.Index != index
            || incoming.IndexTerm != request.LastIncludedTerm)
        {
            if (request.Offset != 0)
            {
                Send(leader, new InstallSnapshotResult(index, 0, Done: false));
                return;
            }

            incoming = new IncomingSnapshot(leader, term, index, request.LastIncludedTerm);
            _incoming = incoming;
        }

        if (request.Offset != incoming.Data.WrittenCount)
        {
            Send(leader, new InstallSnapshotResult(index, incoming.Data.WrittenCount, Done: false));
            return;
        }

        incoming.Data.Write(request.Data.Span);
        if (!request.Done)
        {
            Send(leader, new InstallSnapshotResult(index, incoming.Data.WrittenCount, Done: false));
            return;
        }

        _incoming = null;
        var snapshot = new SnapshotMetadata(index, request.LastIncludedTerm, request.Configuration);
        InstallFromLeader(snapshot, incoming.Data.WrittenMemory.ToArray());
        Send(leader, new InstallSnapshotResult(index, incoming.Data.WrittenCount, Done: true));
    }

    /// <summary>
    /// §7: keeps the log after the snapshot if the log holds the snapshot's last entry, otherwise
    /// discards the log. The snapshot is committed, so the commit index moves up to it.
    /// </summary>
    private void InstallFromLeader(SnapshotMetadata snapshot, ReadOnlyMemory<byte> data)
    {
        var index = snapshot.LastIncludedIndex;
        if (index <= _log.LastIndex && _log.TermAt(index) == snapshot.LastIncludedTerm)
        {
            _log.CompactTo(index);
        }
        else
        {
            _log.ResetTo(index, snapshot.LastIncludedTerm);
            _configurationEntries.Clear();
            _dissolveEntries.Clear();
        }

        OnLogRebased(snapshot.Configuration);

        _persistedIndex = Math.Max(index, Math.Min(_persistedIndex, _log.LastIndex));
        CommitIndex = Math.Max(CommitIndex, index);
        _snapshot = snapshot;
        _install = new SnapshotInstall(snapshot, data);
    }

    private sealed class IncomingSnapshot(NodeId leader, long term, long index, long indexTerm)
    {
        public NodeId Leader { get; } = leader;

        public long Term { get; } = term;

        public long Index { get; } = index;

        public long IndexTerm { get; } = indexTerm;

        public ArrayBufferWriter<byte> Data { get; } = new();
    }
}
