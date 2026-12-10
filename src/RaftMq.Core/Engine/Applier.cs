using System.Threading.Channels;
using Microsoft.Extensions.Logging;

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
/// </remarks>
internal sealed partial class Applier : IAsyncDisposable
{
    private readonly IStateMachine _stateMachine;
    private readonly ClientSessions _sessions;
    private readonly ILogger _logger;
    private readonly Channel<LogEntry> _entries = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Dictionary<long, Proposal> _proposals = [];
    private readonly PriorityQueue<TaskCompletionSource, long> _waiters = new();
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _loop;
    private long _appliedIndex;
    private int _disposed;

    /// <summary>
    /// Starts the applier loop.
    /// </summary>
    /// <param name="stateMachine">The state machine to apply to.</param>
    /// <param name="appliedIndex">The index the state machine already holds, such as a snapshot's.</param>
    /// <param name="sessions">The client sessions as of <paramref name="appliedIndex"/>.</param>
    /// <param name="logger">Where to log.</param>
    public Applier(IStateMachine stateMachine, long appliedIndex, ClientSessions sessions, ILogger logger)
    {
        _stateMachine = stateMachine;
        _sessions = sessions;
        _appliedIndex = appliedIndex;
        _logger = logger;
        _loop = Task.Run(RunAsync, CancellationToken.None);
    }

    /// <summary>
    /// Gets the index of the last entry applied.
    /// </summary>
    public long AppliedIndex => Volatile.Read(ref _appliedIndex);

    /// <summary>
    /// Queues a committed entry. Entries must come in index order without gaps.
    /// </summary>
    public void Enqueue(LogEntry entry) => _entries.Writer.TryWrite(entry);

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
                while (_entries.Reader.TryRead(out var entry))
                {
                    await ApplyAsync(entry, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: the entry in progress applies again on the next start.
        }
    }

    private async ValueTask ApplyAsync(LogEntry entry, CancellationToken ct)
    {
        ReadOnlyMemory<byte> result = default;
        Exception? error = null;
        var admission = _sessions.Admit(entry);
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

    [LoggerMessage(EventId = 2101, Level = LogLevel.Debug, Message = "The state machine threw applying entry {Index}; the entry counts as applied.")]
    private static partial void LogApplyFailed(ILogger logger, Exception exception, long index);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Debug, Message = "Skipped command entry {Index} of proposal {ProposalId}: {Reason}.")]
    private static partial void LogSkipped(ILogger logger, long index, ProposalId proposalId, string reason);

    private readonly record struct Proposal(long Term, TaskCompletionSource<ReadOnlyMemory<byte>> Completion);
}
