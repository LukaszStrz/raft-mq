using System.Collections.Concurrent;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Storage;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// One simulated node: a <see cref="RaftStateMachine"/> stepped by the simulation on one thread,
/// talking through an <see cref="InMemoryTransport"/>, with a disk whose writes take time and are
/// lost if the node crashes first.
/// </summary>
/// <remarks>
/// It follows the rules of <see cref="RaftNode"/>, which runs on its own threads and so cannot be
/// replayed step by step: writes complete in order; every message waits for the latest term-and-vote
/// write, an <see cref="AppendEntriesResult"/> also for the latest log write; a completed log write
/// is reported to the machine as <see cref="LogPersisted"/>; committed entries are applied in order,
/// through the replicated <see cref="ClientSessions"/>; a read completes once its read index is applied.
/// Snapshots follow the <see cref="Applier"/>: once enough entries are applied and durable, the
/// node stores a snapshot of its sessions (the simulated state machine has no other state) with
/// the configuration as of its last applied entry, and compacts its log; a leader sends it in chunks read from the disk to a follower too far behind.
/// Every node broadcasts a discovery heartbeat each discovery interval, and a leader steps
/// <see cref="NodeHeard"/> for each one it receives, so it adds and promotes the nodes it hears; a
/// leaving node also broadcasts <see cref="Leave"/>, which a leader steps as <see cref="LeaveHeard"/>.
/// A crash loses the machine, the writes in flight, the held messages and what was applied; a
/// restart loads the disk and its snapshot, as <see cref="RaftNode"/> does on start.
/// </remarks>
internal sealed class SimNode : IDisposable
{
    private const string Incarnation = "simulation";

    private readonly Simulation _simulation;
    private InMemoryStorage _disk = new();
    private readonly List<long> _durableTerms = [];
    private readonly ConcurrentQueue<Envelope> _inbox = new();
    private readonly Queue<PendingWrite> _writes = new();
    private readonly List<(long RequiredWrite, OutboundMessage Message)> _held = [];
    private readonly Dictionary<Guid, long> _readsAwaitingIndex = [];
    private readonly List<(Guid Id, long Index)> _readsAwaitingApply = [];

    private InMemoryTransport? _transport;
    private long _lastWrite;
    private long _durableWrite;
    private long _lastTermAndVoteWrite;
    private long _lastLogWrite;
    private DateTimeOffset _lastWriteDue;
    private long _commitIndex;
    private bool _startedBefore;
    private ClientSessions? _sessions;
    private SnapshotMetadata? _diskSnapshot;
    private long _snapshotIndex;
    private long _durableLogIndex;
    private readonly List<(long Sequence, long Floor)> _pendingReplacements = [];
    private SnapshotMetadata? _pendingCompaction;
    private ClusterConfiguration _appliedConfiguration = ClusterConfiguration.Empty;
    private DateTimeOffset _nextDiscovery;

    public SimNode(Simulation simulation, NodeId id)
    {
        _simulation = simulation;
        Id = id;
    }

    /// <summary>
    /// Gets the node's id. A node that was removed from the cluster wipes its disk and starts again
    /// under a new id.
    /// </summary>
    public NodeId Id { get; private set; }

    public RaftStateMachine? Machine { get; private set; }

    public bool IsUp => Machine is not null;

    public long AppliedIndex { get; private set; }

    /// <summary>
    /// Gets whether the node led when it started its last leave.
    /// </summary>
    public bool LeftAsLeader { get; private set; }

    /// <summary>
    /// Gets whether the node, leaving as leader, saw another node lead before it was removed: it
    /// handed leadership over instead of removing itself.
    /// </summary>
    public bool HandedOver { get; private set; }

    /// <summary>
    /// Gets when a crashed node restarts.
    /// </summary>
    public DateTimeOffset? RestartAt { get; set; }

    /// <summary>
    /// Gets the term of the entry at <paramref name="index"/> on the disk, or <see langword="null"/>.
    /// </summary>
    public long? DurableTermAt(long index) =>
        index >= 1 && index <= _durableTerms.Count ? _durableTerms[(int)index - 1] : null;

    public void Start(DateTimeOffset now, Random random)
    {
        if (_simulation.Options.BrokenRule == BrokenRule.DiskLostOnRestart && _startedBefore)
        {
            // The checker is not told: the protocol invariants must notice on their own.
            _disk.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _disk = new InMemoryStorage();
            _durableTerms.Clear();
        }

        _startedBefore = true;
        var state = Sync(_disk.LoadAsync());

        var entries = new List<LogEntry>();
        for (var next = state.FirstLogIndex; next <= state.LastLogIndex;)
        {
            var batch = Sync(_disk.ReadAsync(next, 1024));
            entries.AddRange(batch);
            next += batch.Count;
        }

        Machine = new RaftStateMachine(
            Id,
            _simulation.Configuration,
            _simulation.Options.Timing,
            _simulation.Options.Replication,
            random,
            state,
            entries,
            now);
        _commitIndex = Machine.CommitIndex;
        AppliedIndex = _commitIndex;
        _snapshotIndex = _commitIndex;
        _durableLogIndex = Machine.Log.LastIndex;
        _diskSnapshot = state.Snapshot;
        _appliedConfiguration = state.Snapshot?.Configuration ?? _simulation.Configuration;
        _sessions = new ClientSessions(_simulation.Options.Timing.ClientSessionTimeout);
        if (Sync(_disk.OpenSnapshotAsync()) is { } snapshot)
        {
            using (snapshot)
            {
                _sessions = SnapshotFormat.ReadHeader(snapshot, _simulation.Options.Timing.ClientSessionTimeout);
            }
        }

        _simulation.Checker.OnStarted(this);
        _nextDiscovery = now;
        _transport = new InMemoryTransport(_simulation.Hub);
        _transport.StartAsync(new TransportContext(Simulation.ClusterName, Id, OnMessage), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    public void Crash()
    {
        _simulation.Checker.OnCrashed(this, Sync(_disk.LoadAsync()));
        _transport!.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _transport = null;
        Machine = null;
        _inbox.Clear();
        _writes.Clear();
        _held.Clear();
        _readsAwaitingIndex.Clear();
        _readsAwaitingApply.Clear();
        _lastWrite = _durableWrite = _lastTermAndVoteWrite = _lastLogWrite = 0;
        _lastWriteDue = default;
        _commitIndex = 0;
        AppliedIndex = 0;
        _sessions = null;
        _pendingCompaction = null;
        _pendingReplacements.Clear();
    }

    public void Dispose()
    {
        if (IsUp)
        {
            Crash();
        }

        _disk.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Handles what the node received, completes the disk writes that are due and fires its timer.
    /// </summary>
    public void Step(DateTimeOffset now)
    {
        if (Machine is null)
        {
            return;
        }

        while (_inbox.TryDequeue(out var envelope))
        {
            if (envelope.Body is Heartbeat or Leave)
            {
                // As the node does, only a leader looks at discovery heartbeats and leaves.
                if (Machine.Role == RaftRole.Leader)
                {
                    RaftInput input = envelope.Body is Leave ? new LeaveHeard(envelope.From) : new NodeHeard(envelope.From);
                    Handle(Machine.Step(input, now), now);
                }
            }
            else
            {
                Handle(Machine.Step(ReceivedMessage.FromEnvelope(envelope), now), now);
            }
        }

        BroadcastDiscovery(now);

        while (_writes.TryPeek(out var write) && write.Due <= now)
        {
            _writes.Dequeue();
            Complete(write, now);
        }

        if (now >= Machine.NextDeadline)
        {
            Handle(Machine.Step(Tick.Instance, now), now);
        }

        if (LeftAsLeader && Machine.IsLeaving && Machine.Leader is { } leader && leader != Id)
        {
            HandedOver = true;
        }

        if (Machine.IsRemoved)
        {
            if (Machine.IsLeaving)
            {
                _simulation.OnLeft(this);
            }

            Rejoin(now);
        }
    }

    /// <summary>
    /// After the node learned of its removal: wipes its disk, as <see cref="RaftNode"/> does, and
    /// starts again at once as a new node that is not a member, under a new id.
    /// </summary>
    private void Rejoin(DateTimeOffset now)
    {
        var old = Id;
        Crash();
        Sync(_disk.WipeAsync());
        _durableTerms.Clear();
        _diskSnapshot = null;
        Id = _simulation.NewNodeId();
        _simulation.Trace($"{old} was removed: it wiped its disk and starts again as {Id}");
        _simulation.Checker.OnWiped();
        Start(now, _simulation.NewRandom());
    }

    /// <summary>
    /// Proposes <paramref name="command"/> with its session header if the node leads, as a leader
    /// does with its own and forwarded proposals. Returns the new entry, or <see langword="null"/>.
    /// </summary>
    public LogEntry? Propose(ProposalHeader header, byte[] command, DateTimeOffset now)
    {
        if (Machine is not { Role: RaftRole.Leader })
        {
            return null;
        }

        var result = Machine.Step(new Propose(LogEntryKind.Command, header.Prepend(command)), now);
        var entry = result.Log?.Entries[^1];
        Handle(result, now);
        return entry;
    }

    /// <summary>
    /// Starts a leadership transfer to the most up-to-date voter if the node leads. Returns whether
    /// a transfer is in progress.
    /// </summary>
    public bool TransferLeadership(DateTimeOffset now)
    {
        if (Machine is not { Role: RaftRole.Leader })
        {
            return false;
        }

        Handle(Machine.Step(new TransferLeadership(null), now), now);
        return Machine.TransferTarget is not null;
    }

    /// <summary>
    /// Asks the node, if it leads, to add or remove a member. Returns its answer.
    /// </summary>
    public MembershipOutcome? ChangeMembership(NodeId node, MembershipAction action, DateTimeOffset now)
    {
        if (Machine is not { Role: RaftRole.Leader })
        {
            return null;
        }

        var result = Machine.Step(new ChangeMembership(node, action), now);
        var outcome = Machine.LastMembershipOutcome;
        Handle(result, now);
        return outcome;
    }

    /// <summary>
    /// Starts a read barrier. With <see cref="BrokenRule.StaleReads"/> the node reads its local
    /// state at once instead.
    /// </summary>
    public void Read(Guid id, DateTimeOffset now)
    {
        _simulation.Checker.OnReadStarted(this, id);
        if (_simulation.Options.BrokenRule == BrokenRule.StaleReads)
        {
            _simulation.Checker.OnReadDone(this, id);
            return;
        }

        _readsAwaitingIndex[id] = now.Ticks;
        Handle(Machine!.Step(new ReadRequest(id), now), now);
    }

    /// <summary>
    /// Broadcasts a discovery heartbeat every discovery interval, as the node does, unless a
    /// term-and-vote write is pending: a heartbeat reveals the term, so the round waits for it.
    /// </summary>
    private void BroadcastDiscovery(DateTimeOffset now)
    {
        if (now < _nextDiscovery || _lastTermAndVoteWrite > _durableWrite)
        {
            return;
        }

        _nextDiscovery = now + _simulation.Options.Timing.DiscoveryHeartbeatInterval;
        var heartbeat = new Heartbeat(Machine!.Role == RaftRole.Leader, [], [], []);
        var envelope = new Envelope(ProtocolVersion.Current, Simulation.ClusterName, Id, null, Machine.CurrentTerm, Incarnation, heartbeat);
        Sync(_transport!.BroadcastAsync(JsonMessageSerializer.Default.Serialize(envelope), CancellationToken.None));

        // A leaving node that does not lead asks the leader to remove it with every round.
        if (Machine.IsLeaving && Machine.Role != RaftRole.Leader)
        {
            BroadcastLeave();
        }
    }

    /// <summary>
    /// Starts leaving the cluster gracefully, as <see cref="RaftNode.LeaveAsync"/> does: a leader
    /// hands leadership over first, and a node that does not lead broadcasts <see cref="Leave"/> at
    /// once and with every discovery round until it is removed. A crash ends the leave.
    /// </summary>
    public void StartLeaving(DateTimeOffset now)
    {
        LeftAsLeader = Machine!.Role == RaftRole.Leader;
        HandedOver = false;
        Handle(Machine.Step(StartLeave.Instance, now), now);
        if (Machine.Role != RaftRole.Leader && _lastTermAndVoteWrite <= _durableWrite)
        {
            BroadcastLeave();
        }
    }

    private void BroadcastLeave()
    {
        var envelope = new Envelope(ProtocolVersion.Current, Simulation.ClusterName, Id, null, Machine!.CurrentTerm, Incarnation, new Leave());
        Sync(_transport!.BroadcastAsync(JsonMessageSerializer.Default.Serialize(envelope), CancellationToken.None));
    }

    private ValueTask OnMessage(InboundMessage message)
    {
        var envelope = JsonMessageSerializer.Default.Deserialize(message.Payload);
        if (envelope.To is null && envelope.From != Id && envelope.Body is Heartbeat or Leave)
        {
            _inbox.Enqueue(envelope);
        }
        else if (envelope.To == Id && envelope.Body is RequestVote or RequestVoteResult or AppendEntries or AppendEntriesResult or TimeoutNow or ReadIndex or ReadIndexResult
            or InstallSnapshot or InstallSnapshotResult or Removed)
        {
            _inbox.Enqueue(envelope);
        }

        return default;
    }

    private void Handle(StepResult result, DateTimeOffset now)
    {
        if (result.IsEmpty)
        {
            return;
        }

        var machine = Machine!;
        _simulation.Checker.OnStep(this, result);
        if (result.Log is { } log)
        {
            _simulation.Checker.OnAppended(this, log);
        }

        if (result.Persist is not null || result.Log is not null || result.InstallSnapshot is not null)
        {
            var sequence = ++_lastWrite;
            if (result.Persist is not null)
            {
                _lastTermAndVoteWrite = sequence;
            }

            if (result.Log is not null || result.InstallSnapshot is not null)
            {
                _lastLogWrite = sequence;
            }

            // Writes complete in order, each after its own disk latency.
            var due = now + _simulation.DrawDiskLatency();
            _lastWriteDue = due > _lastWriteDue ? due : _lastWriteDue;
            _writes.Enqueue(new PendingWrite(sequence, _lastWriteDue, result.Persist, result.Log, result.InstallSnapshot));
            var floor = Math.Min(
                result.Log?.TruncateFrom ?? long.MaxValue,
                result.InstallSnapshot is { } replacing ? replacing.Metadata.LastIncludedIndex + 1 : long.MaxValue);
            if (floor != long.MaxValue)
            {
                _pendingReplacements.Add((sequence, floor));
            }
        }

        if (result.InstallSnapshot is { } install)
        {
            // The applier restores the snapshot's sessions; entries it covers are never applied here.
            var index = install.Metadata.LastIncludedIndex;
            _simulation.Checker.OnSnapshotInstalled(this, install.Metadata);
            using (var data = SnapshotFormat.OpenRead(install.Data))
            {
                _sessions = SnapshotFormat.ReadHeader(data, _simulation.Options.Timing.ClientSessionTimeout);
            }

            _commitIndex = Math.Max(_commitIndex, index);
            if (index > AppliedIndex)
            {
                _appliedConfiguration = install.Metadata.Configuration;
            }

            AppliedIndex = Math.Max(AppliedIndex, index);
            _snapshotIndex = Math.Max(_snapshotIndex, index);
        }

        if (result.StatusChanged is { } status)
        {
            _simulation.Trace($"{Id} is {status.Role} in term {status.Term}");
            _simulation.Checker.OnStatus(this, status);
        }

        if (result.CommitIndex is { } commit && commit > _commitIndex)
        {
            _simulation.Checker.OnCommitted(this, _commitIndex + 1, commit);
            _commitIndex = commit;
            for (var index = AppliedIndex + 1; index <= commit; index++)
            {
                var entry = machine.Log[index];
                _simulation.Checker.OnApplied(this, index, entry);
                Apply(entry);
                AppliedIndex = index;
                SnapshotIfDue(entry);
            }
        }

        foreach (var read in result.Reads)
        {
            if (!_readsAwaitingIndex.Remove(read.RequestId))
            {
                continue;
            }

            if (read.Index is { } readIndex)
            {
                _readsAwaitingApply.Add((read.RequestId, readIndex));
            }
            else
            {
                _simulation.Checker.OnReadFailed(read.RequestId);
            }
        }

        if (_readsAwaitingApply.Count > 0)
        {
            foreach (var (id, readIndex) in _readsAwaitingApply)
            {
                if (readIndex <= AppliedIndex)
                {
                    _simulation.Checker.OnReadDone(this, id);
                }
            }

            _readsAwaitingApply.RemoveAll(r => r.Index <= AppliedIndex);
        }

        foreach (var message in result.Messages)
        {
            Dispatch(message);
        }

        foreach (var request in result.SnapshotChunks)
        {
            SendChunk(request);
        }

        // The applier reports a stored snapshot to the loop later, as a new input.
        if (_pendingCompaction is { } compaction)
        {
            _pendingCompaction = null;
            Handle(machine.Step(new CompactLog(compaction), now), now);
        }
    }

    private void Dispatch(OutboundMessage message)
    {
        var required = message.Body is AppendEntriesResult or InstallSnapshotResult
            ? Math.Max(_lastTermAndVoteWrite, _lastLogWrite)
            : _lastTermAndVoteWrite;
        if (required <= _durableWrite || _simulation.Options.BrokenRule == BrokenRule.SkipDurabilityBarrier)
        {
            Send(message);
        }
        else
        {
            _held.Add((required, message));
        }
    }

    /// <summary>
    /// Reads a chunk of the snapshot on the disk and sends it, as <see cref="SnapshotStore"/> does,
    /// unless the disk holds another snapshot by now.
    /// </summary>
    private void SendChunk(SnapshotChunkRequest request)
    {
        var snapshot = request.Snapshot;
        if (_diskSnapshot?.LastIncludedIndex != snapshot.LastIncludedIndex || Sync(_disk.OpenSnapshotAsync()) is not { } stream)
        {
            return;
        }

        using (stream)
        {
            var size = _simulation.Options.Replication.SnapshotChunkBytes;
            stream.Position = Math.Min(request.Offset, stream.Length);
            var buffer = new byte[size];
            var read = stream.ReadAtLeast(buffer, size, throwOnEndOfStream: false);
            _simulation.Checker.OnChunkSent(read, size);
            var body = new InstallSnapshot(snapshot.LastIncludedIndex, snapshot.LastIncludedTerm, snapshot.Configuration, request.Offset, buffer.AsMemory(0, read), stream.Position >= stream.Length);
            Dispatch(new OutboundMessage(request.To, request.Term, body));
        }
    }

    /// <summary>
    /// Takes a snapshot once enough entries are applied since the last one and the entry is
    /// durable, as the applier does, and stores it at once.
    /// </summary>
    private void SnapshotIfDue(LogEntry entry)
    {
        var threshold = _simulation.Options.Replication.SnapshotThresholdEntries;
        // As the node does: only entries stored durably that no queued write will replace.
        if (entry.Index - _snapshotIndex < threshold
            || entry.Index > _durableLogIndex
            || _pendingReplacements.Any(p => entry.Index >= p.Floor))
        {
            return;
        }

        _snapshotIndex = entry.Index;
        if (_diskSnapshot?.LastIncludedIndex >= entry.Index)
        {
            return;
        }

        var metadata = new SnapshotMetadata(entry.Index, entry.Term, _appliedConfiguration);
        using var data = new MemoryStream();
        SnapshotFormat.WriteHeader(data, _sessions!);
        data.Position = 0;
        Sync(_disk.SaveSnapshotAsync(metadata, data));
        _diskSnapshot = metadata;
        _pendingCompaction = metadata;
        _simulation.Checker.OnSnapshotTaken();
    }

    /// <summary>
    /// Runs a committed entry through the client sessions, as the applier does, and "applies" a
    /// command by caching its command bytes as the result.
    /// </summary>
    private void Apply(LogEntry entry)
    {
        if (entry.Kind == LogEntryKind.Configuration)
        {
            _appliedConfiguration = ConfigurationPayload.Decode(entry.Payload.Span);
        }

        var admission = _sessions!.Admit(entry);
        if (_simulation.Options.BrokenRule == BrokenRule.NoDeduplication && admission.Verdict is AdmissionVerdict.Duplicate or AdmissionVerdict.BelowFloor)
        {
            admission = admission with { Verdict = AdmissionVerdict.Apply };
        }

        if (admission.Verdict == AdmissionVerdict.Apply)
        {
            _sessions.Record(admission.Id!.Value, new CachedOutcome(false, admission.Command));
        }

        _simulation.Checker.OnAdmitted(this, entry, admission, _sessions.LastExpired);
    }

    private void Complete(PendingWrite write, DateTimeOffset now)
    {
        if (write.TermAndVote is { } termAndVote)
        {
            Sync(_disk.SaveTermAndVoteAsync(termAndVote.Term, termAndVote.VotedFor));
        }

        if (write.Snapshot is { Metadata: var snapshot } install && !(_diskSnapshot?.LastIncludedIndex >= snapshot.LastIncludedIndex))
        {
            using (var data = SnapshotFormat.OpenRead(install.Data))
            {
                Sync(_disk.SaveSnapshotAsync(snapshot, data));
            }

            // The disk keeps its log after the snapshot only if it holds the snapshot's last entry;
            // either way the snapshot holds the committed entries up to it.
            var index = snapshot.LastIncludedIndex;
            if (DurableTermAt(index) != snapshot.LastIncludedTerm)
            {
                _durableTerms.Clear();
            }

            for (var at = 1L; at <= index; at++)
            {
                var term = _simulation.Checker.CommittedTermAt(at) ?? 0;
                if (at <= _durableTerms.Count)
                {
                    _durableTerms[(int)at - 1] = term;
                }
                else
                {
                    _durableTerms.Add(term);
                }
            }

            _diskSnapshot = snapshot;
            _durableLogIndex = index;
        }

        if (write.Log is { } log)
        {
            var truncated = false;
            if (log.TruncateFrom is { } from && from <= _durableTerms.Count)
            {
                Sync(_disk.TruncateFromAsync(from));
                _durableTerms.RemoveRange((int)from - 1, _durableTerms.Count - (int)from + 1);
                truncated = true;
            }

            if (log.TruncateFrom is { } truncatedFrom)
            {
                _durableLogIndex = Math.Min(_durableLogIndex, truncatedFrom - 1);
            }

            if (!log.Entries.IsEmpty)
            {
                Sync(_disk.AppendAsync(log.Entries));
                _durableTerms.AddRange(log.Entries.Select(e => e.Term));
                _durableLogIndex = log.Entries[^1].Index;
            }

            if (truncated)
            {
                _simulation.Checker.OnDurableTruncate(this, log.TruncateFrom!.Value);
            }
        }

        _durableWrite = write.Sequence;
        _pendingReplacements.RemoveAll(p => p.Sequence <= write.Sequence);
        foreach (var (required, message) in _held)
        {
            if (required <= _durableWrite)
            {
                Send(message);
            }
        }

        _held.RemoveAll(h => h.RequiredWrite <= _durableWrite);

        if (write.Log is { Entries: [.., var last] })
        {
            Handle(Machine!.Step(new LogPersisted(last.Index, last.Term), now), now);
        }
    }

    private void Send(OutboundMessage message)
    {
        var envelope = new Envelope(ProtocolVersion.Current, Simulation.ClusterName, Id, message.To, message.Term, Incarnation, message.Body);
        Sync(_transport!.SendAsync(message.To, JsonMessageSerializer.Default.Serialize(envelope), CancellationToken.None));
    }

    private static void Sync(ValueTask task)
    {
        if (!task.IsCompletedSuccessfully)
        {
            task.AsTask().GetAwaiter().GetResult();
        }
    }

    private static T Sync<T>(ValueTask<T> task) =>
        task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();

    private sealed record PendingWrite(long Sequence, DateTimeOffset Due, TermAndVote? TermAndVote, LogWrite? Log, SnapshotInstall? Snapshot);
}
