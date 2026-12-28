using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <summary>
/// The applier loop: applies committed entries to the <see cref="IStateMachine"/> in log order,
/// apart from the node's event loop, and completes the proposals waiting on them.
/// </summary>
/// <remarks>
/// <para>
/// The event loop hands it committed entries with <see cref="Enqueue"/>, in index order, and
/// registers the proposals it appended with <see cref="Register"/> before their entries can
/// commit. A proposal completes with the result of its entry if the entry applied at its index has
/// the proposal's term; any other entry at that index means the proposal's entry was replaced, so
/// its outcome is reported as unknown.
/// </para>
/// <para>
/// Before a command reaches the state machine, the replicated <see cref="ClientSessions"/> decide
/// whether it applies: a duplicate of a command already applied is skipped and its proposal gets
/// the cached outcome, and a command at or below its client's floor is skipped and its proposal's
/// outcome is unknown.
/// </para>
/// <para>
/// With a <see cref="SnapshotPolicy"/>, the applier also takes snapshots: once enough entries or
/// payload bytes have been applied since the last one, it writes the sessions and the state
/// machine's snapshot (<see cref="SnapshotFormat"/>) to memory, stores them and reports the
/// snapshot, so that the node compacts its log. It snapshots only at an index the node's log has
/// stored durably, because storage compacts its log against the entry the snapshot ends at. It puts
/// a snapshot off while the node, as leader, sends the last one to a follower
/// (<see cref="SnapshotPolicy.Held"/>), until the log has grown past a limit. A
/// snapshot the node received from the leader comes through <see cref="Restore"/>, in order with
/// the entries, and replaces the state machine's state and the sessions.
/// </para>
/// <para>
/// It also keeps the replicated <see cref="SplitBootstrapState"/> and decides each
/// <see cref="LogEntryKind.Dissolve"/> entry at its log position: if no application command was
/// applied before it, the cluster dissolves, and the applier applies nothing after it; otherwise
/// the entry records the other incarnation. Either way it reports the decision.
/// </para>
/// </remarks>
internal sealed partial class Applier : IAsyncDisposable
{
    private readonly IStateMachine _stateMachine;
    private readonly SnapshotPolicy? _snapshots;
    private readonly Action<Exception>? _failed;
    private readonly Action<DissolveDecision>? _dissolveApplied;
    private readonly ILogger _logger;
    private readonly Channel<object> _entries = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Dictionary<long, Proposal> _proposals = [];
    private readonly PriorityQueue<TaskCompletionSource, long> _waiters = new();
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _loop;
    private ClientSessions _sessions;
    private ClusterConfiguration _configuration;
    private SplitBootstrapState _split;
    private bool _dissolved;
    private long _appliedIndex;
    private long _snapshotIndex;
    private long _bytesSinceSnapshot;
    private int _disposed;

    /// <summary>
    /// Starts the applier loop.
    /// </summary>
    /// <param name="stateMachine">The state machine to apply to.</param>
    /// <param name="appliedIndex">The index the state machine already holds, such as a snapshot's.</param>
    /// <param name="sessions">The client sessions as of <paramref name="appliedIndex"/>.</param>
    /// <param name="logger">Where to log.</param>
    /// <param name="snapshots">When to take snapshots and where to store them, or <see langword="null"/> to take none.</param>
    /// <param name="failed">
    /// Called once if the loop stops on an error, such as a snapshot from the leader that cannot be
    /// restored: the state machine no longer follows the log, so the node must stop.
    /// </param>
    /// <param name="split">The split-bootstrap state as of <paramref name="appliedIndex"/>, or <see langword="null"/> for none.</param>
    /// <param name="dissolveApplied">Called from the applier loop with the decision of each <see cref="LogEntryKind.Dissolve"/> entry applied.</param>
    public Applier(
        IStateMachine stateMachine,
        long appliedIndex,
        ClientSessions sessions,
        ILogger logger,
        SnapshotPolicy? snapshots = null,
        Action<Exception>? failed = null,
        SplitBootstrapState? split = null,
        Action<DissolveDecision>? dissolveApplied = null)
    {
        _failed = failed;
        _dissolveApplied = dissolveApplied;
        _split = split ?? SplitBootstrapState.Empty;
        _stateMachine = stateMachine;
        _sessions = sessions;
        _snapshots = snapshots;
        _configuration = snapshots?.Configuration ?? ClusterConfiguration.Empty;
        _appliedIndex = appliedIndex;
        _snapshotIndex = appliedIndex;
        _logger = logger;
        _loop = Task.Run(RunAsync, CancellationToken.None);
    }

    /// <summary>
    /// Gets the index of the last entry applied.
    /// </summary>
    public long AppliedIndex => Volatile.Read(ref _appliedIndex);

    /// <summary>
    /// Gets the split-bootstrap state as of the last entry applied.
    /// </summary>
    public SplitBootstrapState SplitState => Volatile.Read(ref _split);

    /// <summary>
    /// Queues a committed entry. Entries must come in index order without gaps.
    /// </summary>
    public void Enqueue(LogEntry entry) => _entries.Writer.TryWrite(entry);

    /// <summary>
    /// Queues a snapshot received from the leader. It replaces the state once the entries queued
    /// before it are applied; the entries queued after it must follow its last index.
    /// </summary>
    public void Restore(SnapshotInstall snapshot) => _entries.Writer.TryWrite(snapshot);

    /// <summary>
    /// Sets the first configuration of a node that discovered with none, before any entry is queued:
    /// the applier follows the configuration entries it applies from there.
    /// </summary>
    public void Initialize(ClusterConfiguration configuration) =>
        _entries.Writer.TryWrite(new InitialConfiguration(configuration));

    /// <summary>
    /// Registers a proposal whose entry the leader appended at <paramref name="index"/> in
    /// <paramref name="term"/>.
    /// </summary>
    public void Register(long index, long term, TaskCompletionSource<ReadOnlyMemory<byte>> completion)
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                completion.TrySetException(new ProposalOutcomeUnknownException("The node stopped before the command was applied: it may or may not be applied."));
                return;
            }

            _proposals[index] = new Proposal(term, completion);
        }
    }

    /// <summary>
    /// Waits until the entry at <paramref name="index"/> is applied. The task fails with
    /// <see cref="ObjectDisposedException"/> if the applier stops first.
    /// </summary>
    public Task WaitForAppliedAsync(long index)
    {
        lock (_lock)
        {
            if (AppliedIndex >= index)
            {
                return Task.CompletedTask;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromException(new ObjectDisposedException(nameof(Applier)));
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(waiter, index);
            return waiter.Task;
        }
    }

    /// <summary>
    /// Reports the outcome of the proposals at <paramref name="index"/> and after as unknown: the
    /// node removed those entries from its log.
    /// </summary>
    public void Truncated(long index)
    {
        lock (_lock)
        {
            foreach (var at in _proposals.Keys.Where(k => k >= index).ToList())
            {
                _proposals.Remove(at, out var proposal);
                proposal.Completion.TrySetException(new ProposalOutcomeUnknownException("The node lost leadership before the command committed: it may or may not be applied."));
            }
        }
    }

    /// <summary>
    /// Stops the applier: cancels the apply in progress, waits for the loop and reports every
    /// proposal still waiting as of unknown outcome.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _entries.Writer.TryComplete();
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stopping.Dispose();
        lock (_lock)
        {
            foreach (var proposal in _proposals.Values)
            {
                proposal.Completion.TrySetException(new ProposalOutcomeUnknownException("The node stopped before the command was applied: it may or may not be applied."));
            }

            _proposals.Clear();
            while (_waiters.TryDequeue(out var waiter, out _))
            {
                waiter.TrySetException(new ObjectDisposedException(nameof(Applier)));
            }
        }
    }

    private async Task RunAsync()
    {
        var ct = _stopping.Token;
        try
        {
            while (await _entries.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_entries.Reader.TryRead(out var item))
                {
                    if (_dissolved)
                    {
                        // The cluster dissolved: the node wipes its state, so nothing after counts.
                        continue;
                    }

                    if (item is SnapshotInstall snapshot)
                    {
                        await RestoreAsync(snapshot, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (item is InitialConfiguration initial)
                    {
                        _configuration = initial.Configuration;
                        continue;
                    }

                    var entry = (LogEntry)item;
                    if (entry.Index <= AppliedIndex)
                    {
                        // Covered by a snapshot restored since it was queued.
                        continue;
                    }

                    await ApplyAsync(entry, ct).ConfigureAwait(false);
                    await SnapshotIfDueAsync(entry, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: the entry in progress applies again on the next start.
        }
        catch (Exception ex)
        {
            // The state no longer matches the log, and nothing later can be applied on top of it.
            LogLoopFailed(_logger, ex, AppliedIndex);
            _failed?.Invoke(ex);
        }
    }

    private async ValueTask ApplyAsync(LogEntry entry, CancellationToken ct)
    {
        ReadOnlyMemory<byte> result = default;
        Exception? error = null;
        if (entry.Kind == LogEntryKind.Configuration)
        {
            // Snapshots carry the configuration as of their last entry.
            _configuration = ConfigurationPayload.Decode(entry.Payload.Span);
        }

        var admission = _sessions.Admit(entry);
        DecideSplitBootstrap(entry);
        switch (admission.Verdict)
        {
            case AdmissionVerdict.Apply:
                try
                {
                    var command = new LogEntry(entry.Index, entry.Term, entry.Kind, entry.Timestamp, admission.Command);
                    result = await _stateMachine.ApplyAsync(command, ct).ConfigureAwait(false);
                    _sessions.Record(admission.Id!.Value, new CachedOutcome(false, result));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // The command's outcome: the state machine left its state unchanged.
                    LogApplyFailed(_logger, ex, entry.Index);
                    error = ex;
                    _sessions.Record(admission.Id!.Value, new CachedOutcome(true, ApplyFailure.Describe(ex)));
                }

                break;
            case AdmissionVerdict.Duplicate:
                LogSkipped(_logger, entry.Index, admission.Id!.Value, "already applied");
                if (admission.Cached.Failed)
                {
                    error = ApplyFailure.ToException(admission.Cached.Data);
                }
                else
                {
                    result = admission.Cached.Data;
                }

                break;
            case AdmissionVerdict.BelowFloor:
                LogSkipped(_logger, entry.Index, admission.Id!.Value, "at or below its client's floor");
                error = new ProposalOutcomeUnknownException($"Proposal {admission.Id.Value} was settled by its client before its entry committed, so the entry was skipped: it may or may not be applied.");
                break;
        }

        Volatile.Write(ref _appliedIndex, entry.Index);

        Proposal proposal;
        lock (_lock)
        {
            while (_waiters.TryPeek(out var waiter, out var index) && index <= entry.Index)
            {
                _waiters.Dequeue();
                waiter.TrySetResult();
            }

            if (!_proposals.Remove(entry.Index, out proposal))
            {
                return;
            }
        }

        if (proposal.Term != entry.Term)
        {
            proposal.Completion.TrySetException(new ProposalOutcomeUnknownException("Another leader's entry replaced the command's entry: it may or may not be applied."));
        }
        else if (error is not null)
        {
            proposal.Completion.TrySetException(error);
        }
        else
        {
            proposal.Completion.TrySetResult(result);
        }
    }

    /// <summary>
    /// Updates the split-bootstrap state for an entry about to be applied, and decides a
    /// <see cref="LogEntryKind.Dissolve"/> entry at its position: the cluster dissolves only if no
    /// application command was applied before it.
    /// </summary>
    private void DecideSplitBootstrap(LogEntry entry)
    {
        var split = _split;
        if (entry.Kind == LogEntryKind.Command)
        {
            if (!split.CommandApplied)
            {
                Volatile.Write(ref _split, split with { CommandApplied = true });
            }

            return;
        }

        if (entry.Kind != LogEntryKind.Dissolve)
        {
            return;
        }

        if (!DissolvePayload.TryDecode(entry.Payload.Span, out var other))
        {
            throw new InvalidDataException($"Dissolve entry {entry.Index} does not name a valid incarnation.");
        }

        var dissolved = !split.CommandApplied;
        if (dissolved)
        {
            _dissolved = true;
        }
        else
        {
            Volatile.Write(ref _split, split with { Recorded = split.Recorded.Add(other) });
        }

        _dissolveApplied?.Invoke(new DissolveDecision(entry.Index, other, dissolved));
    }

    private async ValueTask RestoreAsync(SnapshotInstall snapshot, CancellationToken ct)
    {
        var index = snapshot.Metadata.LastIncludedIndex;
        if (index <= AppliedIndex)
        {
            return;
        }

        var timeout = _snapshots?.SessionTimeout ?? throw new InvalidOperationException("The applier has no snapshot policy.");
        ClientSessions sessions;
        SplitBootstrapState split;
        using (var data = SnapshotFormat.OpenRead(snapshot.Data))
        {
            sessions = SnapshotFormat.ReadHeader(data, timeout, out split);
            await _stateMachine.RestoreSnapshotAsync(data, ct).ConfigureAwait(false);
        }

        _sessions = sessions;
        Volatile.Write(ref _split, split);
        _configuration = snapshot.Metadata.Configuration;
        _snapshotIndex = index;
        _bytesSinceSnapshot = 0;
        Volatile.Write(ref _appliedIndex, index);
        LogRestored(_logger, index, snapshot.Metadata.LastIncludedTerm);

        lock (_lock)
        {
            while (_waiters.TryPeek(out var waiter, out var at) && at <= index)
            {
                _waiters.Dequeue();
                waiter.TrySetResult();
            }

            // The snapshot covers these entries, so the node never learns their outcome.
            foreach (var at in _proposals.Keys.Where(k => k <= index).ToList())
            {
                _proposals.Remove(at, out var proposal);
                proposal.Completion.TrySetException(new ProposalOutcomeUnknownException("A snapshot from the leader replaced the command's entry: it may or may not be applied."));
            }
        }
    }

    private async ValueTask SnapshotIfDueAsync(LogEntry entry, CancellationToken ct)
    {
        if (_snapshots is not { } policy || _dissolved)
        {
            return;
        }

        _bytesSinceSnapshot += entry.Payload.Length;
        if ((entry.Index - _snapshotIndex < policy.ThresholdEntries && _bytesSinceSnapshot < policy.ThresholdBytes)
            || entry.Index > policy.DurableLogIndex()
            || (policy.Held() && HeldLogBytes(entry.Index, policy) < policy.ThresholdBytes + policy.Store.CurrentBytes))
        {
            return;
        }

        var metadata = new SnapshotMetadata(entry.Index, entry.Term, _configuration);
        try
        {
            using var data = new MemoryStream();
            SnapshotFormat.WriteHeader(data, _sessions, _split);
            await _stateMachine.CreateSnapshotAsync(data, ct).ConfigureAwait(false);
            using var stored = new MemoryStream(data.GetBuffer(), 0, (int)data.Length, writable: false);
            if (await policy.Store.SaveAsync(metadata, stored, ct).ConfigureAwait(false))
            {
                LogSnapshotTaken(_logger, entry.Index, entry.Term, stored.Length);
                policy.Stored(metadata);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The log keeps growing until a later snapshot succeeds; nothing is lost.
            LogSnapshotFailed(_logger, ex, entry.Index);
        }

        // Whether it worked or not, wait for another threshold before the next attempt.
        _snapshotIndex = entry.Index;
        _bytesSinceSnapshot = 0;
    }

    /// <summary>
    /// Gets how far the log has grown since the last snapshot, for the limit on a held one: the
    /// payload bytes, plus <see cref="LogEntrySize.Overhead"/> for each entry past the entry
    /// threshold, so that many tiny entries reach the limit too.
    /// </summary>
    private long HeldLogBytes(long index, SnapshotPolicy policy) =>
        _bytesSinceSnapshot + (Math.Max(0, index - _snapshotIndex - policy.ThresholdEntries) * LogEntrySize.Overhead);

    [LoggerMessage(EventId = 2106, Level = LogLevel.Critical, Message = "The applier stopped after applying up to index {Index}: the state machine no longer follows the log.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception, long index);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Information, Message = "Took a snapshot at index {Index}, term {Term}: {Bytes} bytes.")]
    private static partial void LogSnapshotTaken(ILogger logger, long index, long term, long bytes);

    [LoggerMessage(EventId = 2104, Level = LogLevel.Warning, Message = "Taking a snapshot at index {Index} failed; the log is compacted at a later snapshot.")]
    private static partial void LogSnapshotFailed(ILogger logger, Exception exception, long index);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Information, Message = "Restored the snapshot received from the leader at index {Index}, term {Term}.")]
    private static partial void LogRestored(ILogger logger, long index, long term);

    [LoggerMessage(EventId = 2101, Level = LogLevel.Debug, Message = "The state machine threw applying entry {Index}; the entry counts as applied.")]
    private static partial void LogApplyFailed(ILogger logger, Exception exception, long index);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Debug, Message = "Skipped command entry {Index} of proposal {ProposalId}: {Reason}.")]
    private static partial void LogSkipped(ILogger logger, long index, ProposalId proposalId, string reason);

    private sealed record InitialConfiguration(ClusterConfiguration Configuration);

    private readonly record struct Proposal(long Term, TaskCompletionSource<ReadOnlyMemory<byte>> Completion);
}

/// <summary>
/// When the <see cref="Applier"/> takes snapshots, and what it needs to take them.
/// </summary>
/// <param name="Store">Where snapshots are stored.</param>
/// <param name="ThresholdEntries">How many entries applied since the last snapshot trigger the next one.</param>
/// <param name="ThresholdBytes">How many payload bytes applied since the last snapshot trigger the next one.</param>
/// <param name="SessionTimeout">The client session timeout, for sessions read from a snapshot.</param>
/// <param name="Configuration">The cluster configuration as of the index the applier starts at; the applier follows the configuration entries it applies from there.</param>
/// <param name="DurableLogIndex">The highest index the node's log has stored durably.</param>
/// <param name="Held">
/// Whether a snapshot that is due should wait, because the node is sending the last one. It waits
/// at most until the payload bytes applied since the last snapshot, with an allowance for each entry
/// past <paramref name="ThresholdEntries"/>, reach <paramref name="ThresholdBytes"/> plus the size of that snapshot: a follower that gets the
/// snapshot more slowly than the log grows by as much could not catch up with the log either.
/// </param>
/// <param name="Stored">Called after a snapshot is stored, from the applier loop.</param>
internal sealed record SnapshotPolicy(
    SnapshotStore Store,
    long ThresholdEntries,
    long ThresholdBytes,
    TimeSpan SessionTimeout,
    ClusterConfiguration Configuration,
    Func<long> DurableLogIndex,
    Func<bool> Held,
    Action<SnapshotMetadata> Stored);

/// <summary>
/// How the applier decided a <see cref="LogEntryKind.Dissolve"/> entry.
/// </summary>
/// <param name="Index">The entry's index.</param>
/// <param name="OtherIncarnation">The incarnation of the cluster the entry names.</param>
/// <param name="Dissolved">
/// Whether the cluster dissolves: no application command was applied before the entry. Otherwise
/// the entry recorded <paramref name="OtherIncarnation"/> as a split bootstrap.
/// </param>
internal sealed record DissolveDecision(long Index, string OtherIncarnation, bool Dissolved);
