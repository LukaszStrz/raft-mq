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
/// A crash loses the machine, the writes in flight, the held messages and what was applied; a
/// restart loads the disk, as <see cref="RaftNode"/> does on start.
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

    public SimNode(Simulation simulation, NodeId id)
    {
        _simulation = simulation;
        Id = id;
    }

    public NodeId Id { get; }

    public RaftStateMachine? Machine { get; private set; }

    public bool IsUp => Machine is not null;

    public long AppliedIndex { get; private set; }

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
            RaftReplicationOptions.Default,
            random,
            state,
            entries,
            now);
        _commitIndex = Machine.CommitIndex;
        AppliedIndex = _commitIndex;
        _sessions = new ClientSessions(_simulation.Options.Timing.ClientSessionTimeout);
        _simulation.Checker.OnStarted(this);
        _transport = new InMemoryTransport(_simulation.Hub);
        _transport.StartAsync(new TransportContext(Simulation.ClusterName, Id, OnMessage), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    public void Crash()
    {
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
            Handle(Machine.Step(ReceivedMessage.FromEnvelope(envelope), now), now);
        }

        while (_writes.TryPeek(out var write) && write.Due <= now)
        {
            _writes.Dequeue();
            Complete(write, now);
        }

        if (now >= Machine.NextDeadline)
        {
            Handle(Machine.Step(Tick.Instance, now), now);
        }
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

    private ValueTask OnMessage(InboundMessage message)
    {
        var envelope = JsonMessageSerializer.Default.Deserialize(message.Payload);
        if (envelope.To == Id && envelope.Body is RequestVote or RequestVoteResult or AppendEntries or AppendEntriesResult or TimeoutNow or ReadIndex or ReadIndexResult)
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
        if (result.Log is { } log)
        {
            _simulation.Checker.OnAppended(this, log);
        }

        if (result.Persist is not null || result.Log is not null)
        {
            var sequence = ++_lastWrite;
            if (result.Persist is not null)
            {
                _lastTermAndVoteWrite = sequence;
            }

            if (result.Log is not null)
            {
                _lastLogWrite = sequence;
            }

            // Writes complete in order, each after its own disk latency.
            var due = now + _simulation.DrawDiskLatency();
            _lastWriteDue = due > _lastWriteDue ? due : _lastWriteDue;
            _writes.Enqueue(new PendingWrite(sequence, _lastWriteDue, result.Persist, result.Log));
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
            var required = message.Body is AppendEntriesResult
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
    }

    /// <summary>
    /// Runs a committed entry through the client sessions, as the applier does, and "applies" a
    /// command by caching its command bytes as the result.
    /// </summary>
    private void Apply(LogEntry entry)
    {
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

        if (write.Log is { } log)
        {
            var truncated = false;
            if (log.TruncateFrom is { } from && from <= _durableTerms.Count)
            {
                Sync(_disk.TruncateFromAsync(from));
                _durableTerms.RemoveRange((int)from - 1, _durableTerms.Count - (int)from + 1);
                truncated = true;
            }

            if (!log.Entries.IsEmpty)
            {
                Sync(_disk.AppendAsync(log.Entries));
                _durableTerms.AddRange(log.Entries.Select(e => e.Term));
            }

            if (truncated)
            {
                _simulation.Checker.OnDurableTruncate(this, log.TruncateFrom!.Value);
            }
        }

        _durableWrite = write.Sequence;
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

    private sealed record PendingWrite(long Sequence, DateTimeOffset Due, TermAndVote? TermAndVote, LogWrite? Log);
}
