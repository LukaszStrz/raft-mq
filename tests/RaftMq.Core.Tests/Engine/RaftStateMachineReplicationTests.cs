using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Log replication and commit (Raft paper §5.3 and §5.4.2) on a single state machine.
/// </summary>
public sealed class RaftStateMachineReplicationTests
{
    private static readonly RaftReplicationOptions OneEntryPerBatch = new() { MaxBatchBytes = LogEntrySize.Overhead, MaxInflightAppends = 2 };

    // Follower: consistency check, conflicts and commit (§5.3)

    [Fact]
    public void Follower_appends_entries_after_a_matching_previous_entry_and_acknowledges_them()
    {
        var node = WithLog(B, 1, 1);

        var result = node.Step(Append(A, 1, prevIndex: 1, prevTerm: 1, leaderCommit: 0, Entry(2, 1), Entry(3, 1)), T0);

        node.Log.LastIndex.Should().Be(3);
        result.Log.Should().NotBeNull();
        result.Log!.TruncateFrom.Should().BeNull();
        result.Log.Entries.Select(e => e.Index).Should().Equal(2, 3);
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new AppendEntriesResult(true, 3, 0, 0)));
    }

    [Fact]
    public void Follower_with_a_too_short_log_rejects_with_its_next_index()
    {
        var node = WithLog(B, 1, 1);

        var result = node.Step(Append(A, 1, prevIndex: 3, prevTerm: 1, leaderCommit: 0, Entry(4, 1)), T0);

        result.Log.Should().BeNull();
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new AppendEntriesResult(false, 0, ConflictIndex: 2, ConflictTerm: 0)));
    }

    [Fact]
    public void Follower_with_a_mismatching_previous_entry_rejects_with_the_first_index_of_that_term()
    {
        var node = WithLog(B, 3, 1, 2, 2, 2);

        var result = node.Step(Append(A, 3, prevIndex: 4, prevTerm: 3, leaderCommit: 0), T0);

        result.Log.Should().BeNull();
        node.Log.LastIndex.Should().Be(4);
        result.Messages.Should().Equal(new OutboundMessage(A, 3, new AppendEntriesResult(false, 0, ConflictIndex: 2, ConflictTerm: 2)));
    }

    [Fact]
    public void Follower_truncates_from_the_first_conflicting_entry_and_appends_the_rest()
    {
        var node = WithLog(B, 3, 1, 2, 2);

        var result = node.Step(Append(A, 3, prevIndex: 1, prevTerm: 1, leaderCommit: 0, Entry(2, 3)), T0);

        node.Log.LastIndex.Should().Be(2);
        node.Log.TermAt(2).Should().Be(3);
        result.Log.Should().NotBeNull();
        result.Log!.TruncateFrom.Should().Be(2);
        result.Log.Entries.Should().ContainSingle().Which.Term.Should().Be(3);
        result.Messages.Should().Equal(new OutboundMessage(A, 3, new AppendEntriesResult(true, 2, 0, 0)));
    }

    [Fact]
    public void Follower_keeps_entries_it_already_holds_when_an_old_request_arrives_late()
    {
        var node = WithLog(B, 1, 1, 1, 1);

        var result = node.Step(Append(A, 1, prevIndex: 0, prevTerm: 0, leaderCommit: 0, Entry(1, 1), Entry(2, 1)), T0);

        node.Log.LastIndex.Should().Be(3, "a late or duplicated request must not cut off later entries");
        result.Log.Should().BeNull();
        result.Messages.Should().Equal(new OutboundMessage(A, 1, new AppendEntriesResult(true, 2, 0, 0)));
    }

    [Fact]
    public void Follower_commits_up_to_the_leader_commit_but_not_past_the_entries_it_verified()
    {
        var node = WithLog(B, 1, 1, 1, 1);

        var first = node.Step(Append(A, 1, prevIndex: 1, prevTerm: 1, leaderCommit: 3), T0);
        first.CommitIndex.Should().Be(1, "only index 1 is known to match the leader's log");

        var second = node.Step(Append(A, 1, prevIndex: 3, prevTerm: 1, leaderCommit: 3), T0);
        second.CommitIndex.Should().Be(3);
        node.CommitIndex.Should().Be(3);

        node.Step(Append(A, 1, prevIndex: 3, prevTerm: 1, leaderCommit: 2), T0).CommitIndex
            .Should().BeNull("the commit index never goes back");
    }

    [Fact]
    public void Follower_drops_a_request_whose_entries_do_not_follow_the_previous_index()
    {
        var node = WithLog(B, 1, 1);

        node.Step(Append(A, 1, prevIndex: 1, prevTerm: 1, leaderCommit: 0, Entry(3, 1)), T0).Messages.Should().BeEmpty();
        node.Step(Append(A, 1, prevIndex: 1, prevTerm: 1, leaderCommit: 0, Entry(2, 2)), T0).Messages
            .Should().BeEmpty("an entry cannot have a term above the leader's");
        node.Log.LastIndex.Should().Be(1);
    }

    [Fact]
    public void Follower_never_truncates_a_committed_entry()
    {
        var node = WithLog(B, 2, 1, 1);
        node.Step(Append(A, 2, prevIndex: 2, prevTerm: 1, leaderCommit: 2), T0);
        node.CommitIndex.Should().Be(2);

        var result = node.Step(Append(A, 2, prevIndex: 1, prevTerm: 1, leaderCommit: 2, Entry(2, 2)), T0);

        result.Messages.Should().BeEmpty();
        result.Log.Should().BeNull();
        node.Log.TermAt(2).Should().Be(1);
    }

    // Leader: no-op, timestamps and commit (§5.3, §5.4.2)

    [Fact]
    public void New_leader_stamps_its_no_op_with_its_clock_but_never_before_the_last_entry()
    {
        var future = T0 + TimeSpan.FromHours(1);
        var node = Create(A, log: [new LogEntry(1, 1, LogEntryKind.Command, future, Array.Empty<byte>())], state: State(1, null, 1, 1));
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 2, granted: true), now);

        node.Log[2].Kind.Should().Be(LogEntryKind.NoOp);
        node.Log[2].Timestamp.Should().Be(future, "the previous leader's clock was ahead");

        node.Step(new Propose(LogEntryKind.Command, new byte[] { 1 }), future + TimeSpan.FromSeconds(1));
        node.Log[3].Timestamp.Should().Be(future + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Leader_commits_once_a_majority_holds_its_entry_and_counts_its_own_log_only_when_durable()
    {
        var (node, now) = Leader();

        node.Step(Ack(B, 1, matchIndex: 1), now).CommitIndex.Should().BeNull("the leader's own no-op is not durable yet");

        var result = node.Step(new LogPersisted(1, 1), now);

        result.CommitIndex.Should().Be(1);
        node.CommitIndex.Should().Be(1);
    }

    [Fact]
    public void Leader_ignores_a_durability_report_about_entries_it_no_longer_holds()
    {
        var (node, now) = Leader();
        node.Step(Ack(B, 1, matchIndex: 1), now);

        node.Step(new LogPersisted(1, 7), now).CommitIndex.Should().BeNull();
        node.Step(new LogPersisted(2, 1), now).CommitIndex.Should().BeNull();
    }

    [Fact]
    public void Single_voter_commits_its_no_op_as_soon_as_it_is_durable()
    {
        var node = Create(A, new ClusterConfiguration([A], [], []));
        var now = node.NextDeadline;
        var election = node.Step(Tick.Instance, now);
        node.Role.Should().Be(RaftRole.Leader);

        var result = Persisted(node, election, now);

        result.CommitIndex.Should().Be(1);
    }

    [Fact]
    public void Figure_8_an_old_term_entry_on_a_majority_is_not_committed_by_counting()
    {
        // Raft paper Figure 8, five servers S1..S5 = A..E. (a) S1 led term 2 and replicated index 2
        // to S2. (b) S5 won term 3 and appended its own index 2. (c) S1 wins term 4 and copies its
        // index 2 (term 2) to S3, so a majority (S1, S2, S3) holds it.
        var s1 = Create(A, Five(), State(3, null, 2, 2), log: Entries(1, 2));
        var now = s1.NextDeadline;
        Campaign(s1, now);
        s1.Step(Vote(B, 4, granted: true), now);
        Persisted(s1, s1.Step(Vote(C, 4, granted: true), now), now);
        s1.Status.Should().Be(new RaftStatus(RaftRole.Leader, 4, A));

        s1.Step(Ack(B, 4, matchIndex: 2), now);
        s1.Step(Ack(C, 4, matchIndex: 2), now);

        s1.CommitIndex.Should().Be(0, "index 2 is from term 2, not the leader's term 4");

        // (d) Had S1 committed it, this would lose a committed entry: S5 can still win term 5 with
        // the votes of S2, S3 and S4, whose logs are not more up to date than its own, and then
        // overwrite index 2 on them.
        var s2 = Create(B, Five(), State(4, A, 2, 2), log: Entries(1, 2));
        var vote = s2.Step(RequestVoteFrom(E, 5, lastLogIndex: 2, lastLogTerm: 3), now);
        vote.Messages.Should().Equal(new OutboundMessage(E, 5, new RequestVoteResult(VoteGranted: true, PreVote: false)));
        var overwrite = s2.Step(Append(E, 5, prevIndex: 1, prevTerm: 1, leaderCommit: 0, Entry(2, 3)), now);
        overwrite.Log!.TruncateFrom.Should().Be(2);
        s2.Log.TermAt(2).Should().Be(3);

        // (e) Instead, once a majority holds S1's term-4 entry, it commits, and index 2 with it.
        s1.Step(Ack(B, 4, matchIndex: 3), now).CommitIndex.Should().BeNull("only S1 and S2 hold index 3");
        s1.Step(Ack(C, 4, matchIndex: 3), now).CommitIndex.Should().Be(3);
    }

    // Leader: finding the match point (§5.3)

    [Theory]
    [InlineData(2, 0, 2)] // follower's log too short: retry from its end
    [InlineData(2, 3, 2)] // leader has no entry of the conflicting term: skip that whole term
    [InlineData(2, 2, 4)] // leader has entries of the conflicting term: retry just past its last one
    public void Leader_uses_the_conflict_hint_to_move_back(long conflictIndex, long conflictTerm, long expectedNext)
    {
        var (node, now) = LeaderWithLog(3, 1, 2, 2);

        var result = node.Step(Reject(B, 4, conflictIndex, conflictTerm), now);

        var probe = result.Messages.Should().ContainSingle().Which;
        probe.To.Should().Be(B);
        var append = probe.Body.Should().BeOfType<AppendEntries>().Which;
        append.PrevLogIndex.Should().Be(expectedNext - 1);
        append.PrevLogTerm.Should().Be(node.Log.TermAt(expectedNext - 1));
        append.Entries.Should().Equal(Enumerable.Range((int)expectedNext, (int)(node.Log.LastIndex - expectedNext + 1)).Select(i => node.Log[i]));
        node.ProgressOf(B)!.Probing.Should().BeTrue();
    }

    [Fact]
    public void Leader_never_moves_back_past_a_known_match()
    {
        var (node, now) = LeaderWithLog(3, 1, 2, 2);
        node.Step(Ack(B, 4, matchIndex: 3), now);

        node.Step(Reject(B, 4, conflictIndex: 1, conflictTerm: 0), now);

        node.ProgressOf(B)!.NextIndex.Should().Be(4);
    }

    // Leader: batching and pipelining

    [Fact]
    public void Leader_probes_one_request_at_a_time_then_pipelines_up_to_the_limit()
    {
        var (node, now) = Leader(replication: OneEntryPerBatch);

        for (var i = 0; i < 4; i++)
        {
            node.Step(new Propose(LogEntryKind.Command, Array.Empty<byte>()), now).Messages
                .Should().BeEmpty("the no-op probe is still unanswered");
        }

        var afterProbe = node.Step(Ack(B, 1, matchIndex: 1), now);

        afterProbe.Messages.Select(m => ((AppendEntries)m.Body).PrevLogIndex).Should().Equal(1, 2);
        afterProbe.Messages.Should().AllSatisfy(m => m.To.Should().Be(B));

        var next = node.Step(Ack(B, 1, matchIndex: 2), now);
        next.Messages.Select(m => ((AppendEntries)m.Body).PrevLogIndex).Should().Equal(3);
    }

    [Fact]
    public void Leader_sends_again_what_got_no_answer_for_a_whole_heartbeat_interval()
    {
        var (node, now) = Leader();
        node.Step(Ack(B, 1, matchIndex: 1), now);
        node.Step(Ack(C, 1, matchIndex: 1), now);
        node.Step(new Propose(LogEntryKind.Command, new byte[] { 7 }), now);

        var first = node.Step(Tick.Instance, now + Timing.HeartbeatInterval);
        first.Messages.Should().HaveCount(2).And.AllSatisfy(m =>
            m.Body.Should().BeOfType<AppendEntries>().Which.Entries.Should().BeEmpty("the entry was sent less than an interval ago"));

        // The followers answer the heartbeat, but their match index does not move.
        node.Step(Ack(B, 1, matchIndex: 1), now + Timing.HeartbeatInterval);
        node.Step(Ack(C, 1, matchIndex: 1), now + Timing.HeartbeatInterval);
        var round = node.Step(Tick.Instance, now + (2 * Timing.HeartbeatInterval));

        round.Messages.Should().HaveCount(2).And.AllSatisfy(m =>
        {
            var append = m.Body.Should().BeOfType<AppendEntries>().Which;
            append.PrevLogIndex.Should().Be(1);
            append.Entries.Should().ContainSingle().Which.Index.Should().Be(2);
        });
    }

    [Fact]
    public void Leader_sends_its_commit_index_with_the_next_request()
    {
        var (node, now) = Leader();
        node.Step(new LogPersisted(1, 1), now);
        node.Step(Ack(B, 1, matchIndex: 1), now);
        node.CommitIndex.Should().Be(1);

        var proposal = node.Step(new Propose(LogEntryKind.Command, new byte[] { 7 }), now);

        proposal.Messages.Where(m => m.To == B).Should().ContainSingle()
            .Which.Body.Should().BeOfType<AppendEntries>().Which.LeaderCommit.Should().Be(1);
    }

    [Fact]
    public void Batches_never_exceed_MaxBatchBytes()
    {
        var options = new RaftReplicationOptions { MaxBatchBytes = 4096, MaxInflightAppends = 3 };
        var (node, now) = Leader(replication: options);
        var random = new Random(42);
        var sent = new List<AppendEntries>();
        node.Step(Ack(B, 1, matchIndex: 1), now);

        for (var i = 0; i < 200; i++)
        {
            var payload = new byte[random.Next(0, 600)];
            random.NextBytes(payload);
            Collect(node.Step(new Propose(LogEntryKind.Command, payload), now));
            if (i % 7 == 0 && node.ProgressOf(B) is { } progress)
            {
                Collect(node.Step(Ack(B, 1, progress.NextIndex - 1), now));
            }
        }

        while (node.ProgressOf(B)!.MatchIndex < node.Log.LastIndex)
        {
            Collect(node.Step(Ack(B, 1, node.ProgressOf(B)!.NextIndex - 1), now));
        }

        sent.Should().NotBeEmpty();
        sent.Should().AllSatisfy(a => a.Entries.Sum(LogEntrySize.Estimate).Should().BeLessThanOrEqualTo(options.MaxBatchBytes));
        sent.Should().Contain(a => a.Entries.Length > 1, "small entries are batched together");
        sent.SelectMany(a => a.Entries).Select(e => e.Index).Distinct().Should().HaveCount((int)node.Log.LastIndex - 1);

        void Collect(StepResult result) =>
            sent.AddRange(result.Messages.Where(m => m.To == B).Select(m => (AppendEntries)m.Body).Where(a => !a.Entries.IsEmpty));
    }

    [Fact]
    public void Leader_refuses_an_entry_too_large_for_one_batch()
    {
        var (node, now) = Leader(replication: new RaftReplicationOptions { MaxBatchBytes = 1024 });

        var propose = () => node.Step(new Propose(LogEntryKind.Command, new byte[1024]), now);

        propose.Should().Throw<ArgumentException>();
        node.Log.LastIndex.Should().Be(1);
    }

    [Fact]
    public void Follower_ignores_a_proposal()
    {
        var node = Create(B);

        node.Step(new Propose(LogEntryKind.Command, new byte[] { 1 }), T0).IsEmpty.Should().BeTrue();
        node.Log.LastIndex.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(1000)]
    public void Size_estimate_is_an_upper_bound_of_the_JSON_encoding(int payloadBytes)
    {
        // 0xFB 0xEF 0xBE encodes to "++++" in base64, the character most likely to need JSON escaping.
        var payload = Enumerable.Range(0, payloadBytes).Select(i => (byte)(i % 3 == 0 ? 0xFB : i % 3 == 1 ? 0xEF : 0xBE)).ToArray();
        var entry = new LogEntry(
            long.MaxValue,
            long.MaxValue,
            LogEntryKind.Configuration,
            new DateTimeOffset(9999, 12, 30, 23, 59, 59, TimeSpan.FromHours(-14)).AddTicks(9_999_999),
            payload);

        var with = Size(new AppendEntries(long.MaxValue, long.MaxValue, [entry], long.MaxValue));
        var without = Size(new AppendEntries(long.MaxValue, long.MaxValue, [], long.MaxValue));

        ((long)(with - without)).Should().BeLessThanOrEqualTo(LogEntrySize.Estimate(entry));

        static int Size(AppendEntries body) =>
            JsonMessageSerializer.Default.Serialize(new Envelope(ProtocolVersion.Current, "c", A, B, long.MaxValue, "i", body)).Length;
    }

    private static (RaftStateMachine Node, DateTimeOffset Now) LeaderWithLog(long currentTerm, params long[] terms)
    {
        var node = WithLog(A, currentTerm, terms);
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, currentTerm + 1, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);
        return (node, now);
    }
}
