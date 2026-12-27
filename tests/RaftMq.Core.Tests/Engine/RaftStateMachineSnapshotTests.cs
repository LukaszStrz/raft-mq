using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Log compaction and InstallSnapshot (Raft paper §7) on a single state machine.
/// </summary>
public sealed class RaftStateMachineSnapshotTests
{
    private static readonly SnapshotMetadata AtThree = new(3, 1, ThreeVoters);

    // Leader: compaction and sending the snapshot

    [Fact]
    public void Leader_compacts_its_log_up_to_a_stored_snapshot_of_committed_entries()
    {
        var (node, now) = CommittedLeader();

        node.Step(new CompactLog(AtThree), now);

        node.Log.BaseIndex.Should().Be(3);
        node.Log.BaseTerm.Should().Be(1);
        node.Log.LastIndex.Should().Be(3);
        node.Snapshot.Should().Be(AtThree);
    }

    [Fact]
    public void Compaction_past_the_commit_index_or_of_another_term_is_ignored()
    {
        var (node, now) = CommittedLeader();
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(9)), now);

        node.Step(new CompactLog(new SnapshotMetadata(4, 1, ThreeVoters)), now);
        node.Step(new CompactLog(new SnapshotMetadata(3, 2, ThreeVoters)), now);

        node.Log.BaseIndex.Should().Be(0);
        node.Snapshot.Should().BeNull();
    }

    [Fact]
    public void Leader_sends_the_snapshot_to_a_follower_that_needs_compacted_entries()
    {
        var (node, now) = CompactedLeader();

        var result = node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);

        result.Messages.Should().BeEmpty();
        result.SnapshotChunks.Should().Equal(new SnapshotChunkRequest(C, 1, AtThree, 0));
        node.ProgressOf(C)!.Snapshot.Should().Be(AtThree);
    }

    [Fact]
    public void Leader_sends_one_chunk_at_a_time_and_the_next_one_from_the_offset_the_follower_expects()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);

        node.Step(Tick.Instance, now + Timing.HeartbeatInterval).SnapshotChunks.Should().BeEmpty("the first chunk is unanswered");
        var result = node.Step(ChunkAnswer(C, 1, nextOffset: 100, done: false), now);

        result.SnapshotChunks.Should().Equal(new SnapshotChunkRequest(C, 1, AtThree, 100));
    }

    [Fact]
    public void Leader_resends_a_chunk_left_unanswered_for_a_whole_heartbeat_round()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);
        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now);

        var first = node.Step(Tick.Instance, now += Timing.HeartbeatInterval);
        var second = node.Step(Tick.Instance, now += Timing.HeartbeatInterval);

        first.SnapshotChunks.Should().BeEmpty();
        second.SnapshotChunks.Should().Equal(new SnapshotChunkRequest(C, 1, AtThree, 50));
    }

    [Fact]
    public void Leader_ignores_heartbeat_rejections_while_a_snapshot_is_being_sent()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);
        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now);

        var result = node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);

        result.IsEmpty.Should().BeTrue();
        node.ProgressOf(C)!.SnapshotOffset.Should().Be(50);
    }

    [Fact]
    public void Leader_replicates_entries_after_the_snapshot_once_the_follower_installed_it()
    {
        var (node, now) = CompactedLeader();
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(4)), now);
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);

        var result = node.Step(ChunkAnswer(C, 1, nextOffset: 10, done: true), now);

        var progress = node.ProgressOf(C)!;
        progress.Snapshot.Should().BeNull();
        progress.MatchIndex.Should().Be(3);
        result.Messages.Select(m => m.Body).OfType<AppendEntries>().Should().ContainSingle()
            .Which.Should().Match<AppendEntries>(a => a.PrevLogIndex == 3 && a.PrevLogTerm == 1 && a.Entries.Length == 1);
    }

    [Fact]
    public void Leader_answers_of_another_snapshot_or_term_are_ignored()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);

        node.Step(new ReceivedMessage(C, 1, new InstallSnapshotResult(2, 0, Done: true)), now).IsEmpty.Should().BeTrue();
        node.ProgressOf(C)!.Snapshot.Should().Be(AtThree);
    }

    // Leader: putting its own snapshots off during a transfer

    [Fact]
    public void Leader_holds_snapshots_from_the_first_answered_chunk_until_the_follower_was_sent_the_entries_after_it()
    {
        var (node, now) = CompactedLeader(new RaftReplicationOptions { MaxInflightAppends = 1, MaxBatchBytes = LogEntrySize.Overhead * 2 });
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(4)), now);
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(5)), now);
        node.Step(new LogPersisted(5, 1), now);
        node.Step(Ack(B, 1, 4), now);
        node.Step(Ack(B, 1, 5), now);
        node.CommitIndex.Should().Be(5);

        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);
        node.HoldsSnapshots(now).Should().BeFalse("the follower has not answered yet");

        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now);
        node.HoldsSnapshots(now).Should().BeTrue("a newer snapshot would start the transfer over");

        node.Step(ChunkAnswer(C, 1, nextOffset: 100, done: true), now);
        node.ProgressOf(C)!.Snapshot.Should().BeNull();
        node.HoldsSnapshots(now).Should().BeTrue("a newer snapshot would compact entry 5, which was not sent yet");

        node.Step(Ack(C, 1, 4), now);
        node.HoldsSnapshots(now).Should().BeFalse("every committed entry was sent");
    }

    [Fact]
    public void Leader_stops_holding_snapshots_for_a_follower_without_progress()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);
        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now);

        // An answer that asks for the same bytes again is no progress.
        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now + Timing.HeartbeatInterval);

        node.HoldsSnapshots(now + Timing.SnapshotHoldTimeout - TimeSpan.FromTicks(1)).Should().BeTrue();
        node.HoldsSnapshots(now + Timing.SnapshotHoldTimeout).Should().BeFalse();
    }

    [Fact]
    public void Starting_a_transfer_over_with_a_newer_snapshot_is_no_progress()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);
        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now);
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(4)), now);
        node.Step(new LogPersisted(4, 1), now);
        node.Step(Ack(B, 1, 4), now);
        var newer = new SnapshotMetadata(4, 1, ThreeVoters);

        node.Step(new CompactLog(newer), now);
        node.Step(Tick.Instance, now += Timing.HeartbeatInterval);

        node.ProgressOf(C)!.Snapshot.Should().Be(newer);
        node.HoldsSnapshots(now).Should().BeTrue("the follower answered recently");
        node.HoldsSnapshots(now - Timing.HeartbeatInterval + Timing.SnapshotHoldTimeout).Should().BeFalse("the restart does not extend the hold");
    }

    [Fact]
    public void Node_that_no_longer_leads_does_not_hold_snapshots()
    {
        var (node, now) = CompactedLeader();
        node.Step(Reject(C, 1, conflictIndex: 1, conflictTerm: 0), now);
        node.Step(ChunkAnswer(C, 1, nextOffset: 50, done: false), now);

        node.Step(Heartbeat(B, 2), now);

        node.Role.Should().Be(RaftRole.Follower);
        node.HoldsSnapshots(now).Should().BeFalse();
    }

    // Follower: assembling and installing

    [Fact]
    public void Follower_acknowledges_each_chunk_with_the_offset_it_expects_next()
    {
        var node = Create(B);

        var result = node.Step(Chunk(A, 1, offset: 0, [1, 2], done: false), T0);

        result.InstallSnapshot.Should().BeNull();
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new InstallSnapshotResult(5, 2, Done: false)));
        node.Leader.Should().Be(A);
    }

    [Fact]
    public void Follower_installs_the_snapshot_when_the_last_chunk_arrives()
    {
        var node = WithLog(B, 1, 1, 1);
        node.Step(Chunk(A, 1, offset: 0, [1, 2], done: false), T0);

        var result = node.Step(Chunk(A, 1, offset: 2, [3], done: true), T0);

        result.InstallSnapshot.Should().NotBeNull();
        result.InstallSnapshot!.Metadata.LastIncludedIndex.Should().Be(5);
        result.InstallSnapshot.Data.ToArray().Should().Equal(1, 2, 3);
        result.CommitIndex.Should().Be(5);
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new InstallSnapshotResult(5, 3, Done: true)));
        node.Log.BaseIndex.Should().Be(5);
        node.Log.LastIndex.Should().Be(5, "the log did not hold the snapshot's last entry, so it is discarded");
        node.Snapshot!.LastIncludedIndex.Should().Be(5);
    }

    [Fact]
    public void Follower_keeps_its_log_after_the_snapshot_when_it_holds_the_snapshot_last_entry()
    {
        var node = WithLog(B, 1, 1, 1, 1, 1, 1, 1);

        node.Step(new ReceivedMessage(A, 1, new InstallSnapshot(4, 1, ThreeVoters, 0, new byte[] { 7 }, Done: true)), T0);

        node.Log.BaseIndex.Should().Be(4);
        node.Log.LastIndex.Should().Be(6);
    }

    [Fact]
    public void Follower_discards_a_log_whose_entry_at_the_snapshot_end_has_another_term()
    {
        var node = WithLog(B, 2, 1, 1, 1, 1);

        node.Step(new ReceivedMessage(A, 2, new InstallSnapshot(3, 2, ThreeVoters, 0, new byte[] { 7 }, Done: true)), T0);

        node.Log.BaseIndex.Should().Be(3);
        node.Log.BaseTerm.Should().Be(2);
        node.Log.LastIndex.Should().Be(3);
    }

    [Fact]
    public void Follower_answers_a_chunk_out_of_order_with_the_offset_it_expects()
    {
        var node = Create(B);
        node.Step(Chunk(A, 1, offset: 0, [1, 2], done: false), T0);

        var gap = node.Step(Chunk(A, 1, offset: 5, [9], done: true), T0);
        var repeat = node.Step(Chunk(A, 1, offset: 0, [1, 2], done: false), T0);

        gap.InstallSnapshot.Should().BeNull();
        gap.Messages.Should().Equal(new OutboundMessage(A, 1, new InstallSnapshotResult(5, 2, Done: false)));
        repeat.Messages.Should().Equal(new OutboundMessage(A, 1, new InstallSnapshotResult(5, 2, Done: false)));
    }

    [Fact]
    public void Follower_does_not_mix_chunks_of_another_leader_and_asks_it_to_start_over()
    {
        var node = Create(B);
        node.Step(Chunk(A, 1, offset: 0, [1, 2], done: false), T0);

        var result = node.Step(Chunk(C, 2, offset: 2, [3], done: true), T0);

        result.InstallSnapshot.Should().BeNull();
        result.Messages.Should().Equal(new OutboundMessage(C, 2, new InstallSnapshotResult(5, 0, Done: false)));
    }

    [Fact]
    public void Follower_that_already_committed_the_snapshot_end_reports_it_done_without_installing()
    {
        var node = WithLog(B, 1, 1, 1, 1, 1, 1);
        node.Step(Append(A, 1, prevIndex: 5, prevTerm: 1, leaderCommit: 5), T0);

        var result = node.Step(Chunk(A, 1, offset: 0, [1], done: false), T0);

        result.InstallSnapshot.Should().BeNull();
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new InstallSnapshotResult(5, 1, Done: true)));
        node.Log.BaseIndex.Should().Be(0);
    }

    [Fact]
    public void Follower_rejects_a_chunk_from_a_stale_leader_with_its_term()
    {
        var node = Create(B, state: State(term: 3));

        var result = node.Step(Chunk(A, 2, offset: 0, [1], done: true), T0);

        result.InstallSnapshot.Should().BeNull();
        result.Messages.Should().Equal(new OutboundMessage(A, 3, new InstallSnapshotResult(5, 0, Done: false)));
    }

    [Fact]
    public void Candidate_that_receives_a_chunk_of_its_term_follows_the_sender()
    {
        var node = Create(B);
        Campaign(node);

        node.Step(Chunk(A, node.CurrentTerm, offset: 0, [1], done: false), T0);

        node.Role.Should().Be(RaftRole.Follower);
        node.Leader.Should().Be(A);
    }

    private static ReceivedMessage Chunk(NodeId from, long term, long offset, byte[] data, bool done) =>
        new(from, term, new InstallSnapshot(5, 1, ThreeVoters, offset, data, done));

    private static ReceivedMessage ChunkAnswer(NodeId from, long term, long nextOffset, bool done) =>
        new(from, term, new InstallSnapshotResult(3, nextOffset, done));

    /// <summary>
    /// A leader of term 1 whose no-op and two commands (indexes 1 to 3) are committed with B.
    /// </summary>
    private static (RaftStateMachine Node, DateTimeOffset Now) CommittedLeader(RaftReplicationOptions? replication = null)
    {
        var (node, now) = Leader(replication: replication);
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(2)), now);
        var proposed = node.Step(new Propose(LogEntryKind.Command, CommandPayload(3)), now);
        node.Step(new LogPersisted(3, 1), now);
        node.Step(Ack(B, 1, 3), now);
        node.CommitIndex.Should().Be(3);
        proposed.Log.Should().NotBeNull();
        return (node, now);
    }

    private static (RaftStateMachine Node, DateTimeOffset Now) CompactedLeader(RaftReplicationOptions? replication = null)
    {
        var (node, now) = CommittedLeader(replication);
        node.Step(new CompactLog(AtThree), now);
        return (node, now);
    }
}
