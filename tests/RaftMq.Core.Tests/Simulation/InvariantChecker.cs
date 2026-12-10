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

    private readonly Dictionary<long, NodeId> _leaders = [];
    private readonly Dictionary<(long Index, long Term), (long PreviousTerm, LogEntry Entry)> _entries = [];

    // Index -> the committed entry's term, and the lowest term in which a node saw it committed.
    private readonly Dictionary<long, (long Term, long SeenInTerm)> _committed = [];
    private readonly Dictionary<long, long> _applied = [];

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
    /// Log matching (§5.3): two entries with the same index and term hold the same command, and the
    /// logs agree on the entry before them. By induction the logs are equal up to that index.
    /// </summary>
    public void OnAppended(SimNode node, LogWrite write)
    {
        var log = node.Machine!.Log;
        foreach (var entry in write.Entries)
        {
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
    }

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

    private void CheckStoredByMajority(long index, long term, string when)
    {
        var holders = simulation.Nodes.Count(n => n.DurableTermAt(index) == term);
        if (holders < simulation.Majority)
        {
            simulation.Fail(
                CommittedNeverLost,
                $"Entry {index} of term {term} is committed, but only {holders} of {simulation.Nodes.Count} voters store it durably ({when}).");
        }
    }
}
