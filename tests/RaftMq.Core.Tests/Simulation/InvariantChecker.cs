using RaftMq.Engine;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// The Raft safety properties (Raft paper, Figure 3) the simulation checks as the nodes step. Each
/// hook is called right after the step that caused it, so a failure points at the step that broke
/// the property.
/// </summary>
internal sealed class InvariantChecker(Simulation simulation)
{
    public const string ElectionSafety = "Election safety";
    public const string LogMatching = "Log matching";
    public const string LeaderCompleteness = "Leader completeness";
    public const string StateMachineSafety = "State machine safety";
    public const string CommittedNeverLost = "Committed entries never lost";
    public const string LinearizableReads = "Linearizable reads";
    public const string Liveness = "Liveness";
    public const string AppliedOnce = "No proposal applied twice";
    public const string SessionsAgree = "Sessions agree";
    public const string NoneSkippedWrongly = "No proposal skipped wrongly";
    public const string SnapshotSafety = "Snapshots hold committed entries";
    public const string ChunkSize = "Chunks within SnapshotChunkBytes";
    public const string OneChangeAtATime = "One membership change at a time";
    public const string RemovedStayOut = "Removed nodes stay out";
    public const string MinVotersFloor = "Never below MinVoters";
    public const string DissolveAgrees = "Every member decides a Dissolve alike";
    public const string DataNeverDissolves = "A cluster dissolves only without data";
    public const string DataKeepsIdentity = "A member holding data never gives up its identity";
    public const string SplitReported = "Every disjoint split is detected and reported";

    private readonly Dictionary<long, NodeId> _leaders = [];
    private readonly Dictionary<(long Index, long Term), (long PreviousTerm, LogEntry Entry)> _entries = [];

    // Index -> the committed entry's term, and the lowest term in which a node saw it committed.
    private readonly Dictionary<long, (long Term, long SeenInTerm)> _committed = [];
    private readonly Dictionary<long, long> _applied = [];

    // Index -> whether the Dissolve there dissolved the cluster; and the lowest applied command index.
    private readonly Dictionary<long, bool> _dissolves = [];
    private long _firstCommand = long.MaxValue;

    // Index -> the voters whose majority committed it: the configuration in effect on the first
    // node to see it committed, which is the leader that committed it.
    private readonly Dictionary<long, IReadOnlyCollection<NodeId>> _committedBy = [];

    // Read id -> the highest index committed anywhere when the read started.
    private readonly Dictionary<Guid, long> _reads = [];
    private long _highestCommitted;

    // Per node, the proposals its state machine applied since it started; per index, the sessions'
    // decision and the sessions it expired, as the first node to apply the index took them.
    private readonly Dictionary<NodeId, HashSet<ProposalId>> _executed = [];
    private readonly Dictionary<long, (AdmissionVerdict Verdict, Guid[] Expired)> _admissions = [];

    public int Duplicates { get; private set; }

    public int Expirations { get; private set; }

    public int LeadersElected => _leaders.Count;

    public int ReadsDone { get; private set; }

    public int ReadsFailed { get; private set; }

    public int SnapshotsTaken { get; private set; }

    public int SnapshotsInstalled { get; private set; }

    public int ChunksSent { get; private set; }

    public int CommittedCount => _committed.Count;

    public int Wipes { get; private set; }

    /// <summary>
    /// Gets how many members applied a Dissolve that dissolved their cluster.
    /// </summary>
    public int Dissolved { get; private set; }

    /// <summary>
    /// Gets how many members applied a Dissolve that recorded the split instead.
    /// </summary>
    public int SplitsRecorded { get; private set; }

    /// <summary>
    /// Gets how many members gave up their identity without the Dissolve, after StaleNodeTimeout.
    /// </summary>
    public int Orphans { get; private set; }

    public long? CommittedTermAt(long index) => _committed.TryGetValue(index, out var c) ? c.Term : null;

    /// <summary>
    /// At most one leader per term (§5.2). When a node becomes leader, its log also holds every
    /// entry committed in an earlier term (leader completeness, §5.4).
    /// </summary>
    public void OnStatus(SimNode node, RaftStatus status)
    {
        if (status.Role != RaftRole.Leader)
        {
            return;
        }

        if (_leaders.TryGetValue(status.Term, out var other) && other != node.Id)
        {
            simulation.Fail(ElectionSafety, $"{node.Id} and {other} are both leaders of term {status.Term}.");
        }

        _leaders[status.Term] = node.Id;

        foreach (var (index, committed) in _committed)
        {
            // Only entries committed before this term must be there: a leader of an older term,
            // elected late with votes granted earlier, may lack entries a newer leader committed.
            // Entries the node's snapshot covers are committed ones (checked when it installs one).
            if (committed.SeenInTerm <= status.Term && index > node.Machine!.Log.BaseIndex && node.Machine.Log.TermAt(index) != committed.Term)
            {
                simulation.Fail(
                    LeaderCompleteness,
                    $"{node.Id} leads term {status.Term} without entry {index} of term {committed.Term}, committed in term {committed.SeenInTerm}.");
            }
        }
    }

    /// <summary>
    /// A node crashed. A leadership it held only in memory, before its vote for itself was durable,
    /// never existed for the rest of the cluster: the durability barrier held every message that
    /// revealed it, and the leader counted none of its own entries toward commit, so the entries it
    /// appended in that term are forgotten too. A single voter
    /// becomes leader that way at once, and may lead the same term again after the crash.
    /// </summary>
    public void OnCrashed(SimNode node, RaftMq.Storage.RaftStorageState disk)
    {
        foreach (var (term, leader) in _leaders.Where(l => l.Value == node.Id).ToList())
        {
            if (term > disk.CurrentTerm || (term == disk.CurrentTerm && disk.VotedFor != node.Id))
            {
                // Nobody else led that term, and nothing the leader appended in it left the node.
                _leaders.Remove(term);
                foreach (var key in _entries.Keys.Where(k => k.Term == term).ToList())
                {
                    _entries.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Log matching (§5.3): two entries with the same index and term hold the same command, and the
    /// logs agree on the entry before them. By induction the logs are equal up to that index.
    /// </summary>
    public void OnAppended(SimNode node, LogWrite write)
    {
        var log = node.Machine!.Log;
        foreach (var entry in write.Entries)
        {
            CheckConfigurationEntry(node, entry);
            var previousTerm = log.TermAt(entry.Index - 1)
                ?? throw new InvalidOperationException($"Entry {entry.Index} of {node.Id} has no entry before it.");
            if (!_entries.TryGetValue((entry.Index, entry.Term), out var known))
            {
                _entries.Add((entry.Index, entry.Term), (previousTerm, entry));
                continue;
            }

            if (known.PreviousTerm != previousTerm
                || known.Entry.Kind != entry.Kind
                || !known.Entry.Payload.Span.SequenceEqual(entry.Payload.Span))
            {
                simulation.Fail(
                    LogMatching,
                    $"{node.Id} holds {entry} after term {previousTerm}, but another node holds {known.Entry} after term {known.PreviousTerm}.");
            }
        }
    }

    /// <summary>
    /// A committed index never changes its entry, and at the moment a node learns it is committed a
    /// majority of voters have stored it durably, so no crash can lose it.
    /// </summary>
    public void OnCommitted(SimNode node, long fromIndex, long toIndex)
    {
        var log = node.Machine!.Log;
        var term = node.Machine.CurrentTerm;
        for (var index = fromIndex; index <= toIndex; index++)
        {
            var entryTerm = log.TermAt(index)!.Value;
            if (_committed.TryGetValue(index, out var known))
            {
                if (known.Term != entryTerm)
                {
                    simulation.Fail(
                        StateMachineSafety,
                        $"{node.Id} committed entry {index} of term {entryTerm}, but entry {index} of term {known.Term} was committed before.");
                }

                _committed[index] = (known.Term, Math.Min(known.SeenInTerm, term));
                continue;
            }

            _committed.Add(index, (entryTerm, term));
            _committedBy.Add(index, node.Machine.Configuration.Voters);
            _highestCommitted = Math.Max(_highestCommitted, index);
            CheckStoredByMajority(index, entryTerm, $"{node.Id} saw it committed");
        }
    }

    /// <summary>
    /// A node's durable log dropped entries from <paramref name="fromIndex"/>: every committed entry
    /// there must still be stored by a majority of voters.
    /// </summary>
    public void OnDurableTruncate(SimNode node, long fromIndex)
    {
        foreach (var (index, committed) in _committed)
        {
            if (index >= fromIndex)
            {
                CheckStoredByMajority(index, committed.Term, $"{node.Id} truncated its log from {fromIndex}");
            }
        }
    }

    /// <summary>
    /// State machine safety (§5.4.3): every node applies the same entry at each index, in order.
    /// </summary>
    public void OnApplied(SimNode node, long index, LogEntry entry)
    {
        if (_applied.TryGetValue(index, out var term))
        {
            if (term != entry.Term)
            {
                simulation.Fail(StateMachineSafety, $"{node.Id} applied {entry}, but another node applied the entry of term {term} at {index}.");
            }
        }
        else
        {
            _applied.Add(index, entry.Term);
        }

        if (!_committed.TryGetValue(index, out var committed) || committed.Term != entry.Term)
        {
            simulation.Fail(StateMachineSafety, $"{node.Id} applied {entry}, which is not the committed entry at {index}.");
        }

        if (entry.Kind == LogEntryKind.Command)
        {
            _firstCommand = Math.Min(_firstCommand, index);
        }
    }

    /// <summary>
    /// Every member decides the Dissolve at an index alike, and dissolves exactly when no command
    /// was applied before it.
    /// </summary>
    public void OnDissolveDecided(SimNode node, long index, bool dissolved)
    {
        if (_dissolves.TryGetValue(index, out var earlier) && earlier != dissolved)
        {
            simulation.Fail(DissolveAgrees, $"{node.Id} decided Dissolve {index} {(dissolved ? "dissolves" : "is rejected")}, but another member decided the opposite.");
        }

        _dissolves[index] = dissolved;
        if (dissolved != (_firstCommand > index))
        {
            simulation.Fail(DataNeverDissolves, $"{node.Id} decided Dissolve {index} {(dissolved ? "dissolves" : "is rejected")}, but the first command was applied at {(_firstCommand == long.MaxValue ? "none" : _firstCommand)}.");
        }

        if (dissolved)
        {
            Dissolved++;
        }
        else
        {
            SplitsRecorded++;
        }
    }

    /// <summary>
    /// A member that gives up its identity on its own, without a Dissolve, holds no data: it
    /// applied no command, holds none in its log (its cluster may have committed one it has not
    /// applied, such as after a restart) and recorded no split.
    /// </summary>
    public void OnIdentityGivenUp(SimNode node, SplitBootstrapState split, bool logHoldsCommand)
    {
        if (split.CommandApplied || logHoldsCommand || !split.Recorded.IsEmpty)
        {
            simulation.Fail(DataKeepsIdentity, $"{node.Id} gave up its identity holding data (command applied {split.CommandApplied}, command in log {logHoldsCommand}, splits recorded {split.Recorded.Count}).");
        }

        Orphans++;
    }

    /// <summary>
    /// A removed node can never disrupt the cluster again (dissertation §4.2.3): no node votes for
    /// an id that its committed configuration tombstones, or takes one as a new leader.
    /// </summary>
    public void OnStep(SimNode node, StepResult result)
    {
        var committed = node.Machine!.CommittedConfiguration;
        if (result.Persist is { VotedFor: { } vote } && vote != node.Id && committed.IsTombstoned(vote))
        {
            simulation.Fail(RemovedStayOut, $"{node.Id} voted in term {result.Persist.Value.Term} for {vote}, whose removal it knows to be committed.");
        }

        if (result.StatusChanged is { Leader: { } leader } && leader != node.Id && committed.IsTombstoned(leader))
        {
            simulation.Fail(RemovedStayOut, $"{node.Id} follows {leader} in term {result.StatusChanged.Value.Term}, whose removal it knows to be committed.");
        }

        // Without removals by the application, only stale removal shrinks the cluster, and it never
        // takes the voter count below the floor: MinVoters, or the initial size if smaller.
        var floor = Math.Min(simulation.Options.Replication.MinVoters, simulation.Configuration.Voters.Count);
        if (simulation.Options.SlowOutage && node.Machine.Configuration.Voters.Count < floor)
        {
            simulation.Fail(MinVotersFloor, $"{node.Id} runs with {node.Machine.Configuration}, fewer voters than the floor of {floor}.");
        }
    }

    /// <summary>
    /// A removed node wiped its disk to start again under a new id.
    /// </summary>
    public void OnWiped() => Wipes++;

    /// <summary>
    /// A follower installs a snapshot from the leader: it must end at a committed entry.
    /// </summary>
    public void OnSnapshotInstalled(SimNode node, RaftMq.Storage.SnapshotMetadata snapshot)
    {
        SnapshotsInstalled++;
        simulation.Trace($"{node.Id} installs the snapshot at {snapshot.LastIncludedIndex}, term {snapshot.LastIncludedTerm}");
        if (CommittedTermAt(snapshot.LastIncludedIndex) != snapshot.LastIncludedTerm)
        {
            simulation.Fail(SnapshotSafety, $"{node.Id} installed a snapshot ending at {snapshot.LastIncludedIndex}, term {snapshot.LastIncludedTerm}, which is not a committed entry.");
        }
    }

    /// <summary>
    /// A node took a snapshot of its applied state.
    /// </summary>
    public void OnSnapshotTaken() => SnapshotsTaken++;

    /// <summary>
    /// A leader sent a snapshot chunk: it never carries more than the configured chunk size.
    /// </summary>
    public void OnChunkSent(int bytes, int limit)
    {
        ChunksSent++;
        if (bytes > limit)
        {
            simulation.Fail(ChunkSize, $"A snapshot chunk carried {bytes} bytes, more than {limit}.");
        }
    }

    /// <summary>
    /// A read starts: every entry committed by now, on any node, must be visible to it.
    /// </summary>
    public void OnReadStarted(SimNode node, Guid id) => _reads.Add(id, _highestCommitted);

    /// <summary>
    /// Linearizable reads (dissertation §6.4): once a read barrier passes, the node has applied
    /// every entry that was committed when the read started.
    /// </summary>
    public void OnReadDone(SimNode node, Guid id)
    {
        _reads.Remove(id, out var required);
        ReadsDone++;
        if (node.AppliedIndex < required)
        {
            simulation.Fail(
                LinearizableReads,
                $"{node.Id} passed a read barrier with entries applied up to {node.AppliedIndex}, but entry {required} was committed before the read started.");
        }
    }

    /// <summary>
    /// A read failed because no leader confirmed it, which a caller may retry.
    /// </summary>
    public void OnReadFailed(Guid id)
    {
        _reads.Remove(id);
        ReadsFailed++;
    }

    /// A node (re)starts: it applies the log from the start again, with empty sessions.
    /// </summary>
    public void OnStarted(SimNode node) => _executed[node.Id] = [];

    /// <summary>
    /// Exactly-once apply: a node's state machine applies a proposal at most once; every node takes
    /// the same session decision and expires the same sessions at each index; and a proposal is
    /// skipped as at or below its client's floor only if its client already got its result or gave
    /// up on it.
    /// </summary>
    public void OnAdmitted(SimNode node, LogEntry entry, Admission admission, IReadOnlyList<Guid> expired)
    {
        if (admission.Verdict == AdmissionVerdict.Apply && !_executed[node.Id].Add(admission.Id!.Value))
        {
            simulation.Fail(AppliedOnce, $"{node.Id} applied proposal {admission.Id} again at {entry.Index}.");
        }

        if (_admissions.TryGetValue(entry.Index, out var known))
        {
            if (known.Verdict != admission.Verdict || !known.Expired.SequenceEqual(expired))
            {
                simulation.Fail(
                    SessionsAgree,
                    $"{node.Id} decided {admission.Verdict} and expired [{string.Join(',', expired)}] at {entry.Index}, "
                    + $"another node {known.Verdict} and [{string.Join(',', known.Expired)}].");
            }
        }
        else
        {
            _admissions.Add(entry.Index, (admission.Verdict, [.. expired]));
            Duplicates += admission.Verdict is AdmissionVerdict.Duplicate or AdmissionVerdict.BelowFloor ? 1 : 0;
            Expirations += expired.Count;
        }

        if (admission.Verdict is AdmissionVerdict.Apply or AdmissionVerdict.Duplicate)
        {
            simulation.OnResult(admission.Id!.Value);
        }
        else if (admission.Verdict == AdmissionVerdict.BelowFloor && !simulation.IsSettled(admission.Id!.Value))
        {
            simulation.Fail(NoneSkippedWrongly, $"{node.Id} skipped proposal {admission.Id} at {entry.Index}, which its client still waits for.");
        }
    }

    /// <summary>
    /// Single-server changes (dissertation §4.1): a leader appends a configuration entry only once
    /// the previous one and an entry of its own term are committed, and the entry changes the
    /// membership of at most one node.
    /// </summary>
    private void CheckConfigurationEntry(SimNode node, LogEntry entry)
    {
        var machine = node.Machine!;
        if (entry.Kind != LogEntryKind.Configuration || machine.Role != RaftRole.Leader || entry.Term != machine.CurrentTerm)
        {
            return;
        }

        var commit = machine.CommitIndex;
        if (machine.Log.TermAt(commit) != machine.CurrentTerm)
        {
            simulation.Fail(OneChangeAtATime, $"{node.Id} appended configuration entry {entry.Index} before committing an entry of term {machine.CurrentTerm}.");
        }

        for (var index = Math.Max(commit + 1, machine.Log.FirstIndex); index < entry.Index; index++)
        {
            if (machine.Log[index].Kind == LogEntryKind.Configuration)
            {
                simulation.Fail(OneChangeAtATime, $"{node.Id} appended configuration entry {entry.Index} while entry {index}, a configuration, is not committed.");
            }
        }

        var previous = machine.ConfigurationAt(entry.Index - 1);
        var next = RaftMq.Engine.ConfigurationPayload.Decode(entry.Payload.Span);
        var changed = previous.Voters.Union(previous.Learners).Union(next.Voters).Union(next.Learners)
            .Count(id => previous.IsVoter(id) != next.IsVoter(id) || previous.IsLearner(id) != next.IsLearner(id));
        if (changed > 1)
        {
            simulation.Fail(OneChangeAtATime, $"{node.Id} changed {changed} members at once at entry {entry.Index}: from {previous} to {next}.");
        }
    }

    /// <summary>
    /// Checks that a majority of the voters that committed the entry store it durably, or else a
    /// majority of the voters that committed the latest committed entry: a removed node wipes its
    /// disk, and then only the later majorities still hold the earlier entries. A voter that wiped
    /// its disk and gave up its id (removed, or dissolved after a split bootstrap) counts as a
    /// holder: its id never votes again, so every majority of the voters that are left still
    /// meets a holder, and no leader without the entry can be elected.
    /// </summary>
    private void CheckStoredByMajority(long index, long term, string when)
    {
        var voters = _committedBy[index];
        var holders = HoldersAmong(voters, index, term);
        if (holders + GoneAmong(voters) < (voters.Count / 2) + 1
            && HoldersAmong(_committedBy[_highestCommitted], index, term) + GoneAmong(_committedBy[_highestCommitted])
                < (_committedBy[_highestCommitted].Count / 2) + 1)
        {
            simulation.Fail(
                CommittedNeverLost,
                $"Entry {index} of term {term} is committed, but only {holders} of the {voters.Count} voters that committed it store it durably ({when}).");
        }
    }

    private int HoldersAmong(IReadOnlyCollection<NodeId> voters, long index, long term) =>
        simulation.Nodes.Count(n => voters.Contains(n.Id) && n.DurableTermAt(index) == term);

    // Ids that no node holds any more: a node that wipes its disk starts again under a new id.
    private int GoneAmong(IReadOnlyCollection<NodeId> voters) =>
        voters.Count(id => !simulation.Nodes.Any(n => n.Id == id));
}
