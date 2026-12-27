using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Graceful leave (<see cref="LeaveAsync"/>). The node steps <see cref="StartLeave"/>, so a leader
/// hands leadership over first, and broadcasts <see cref="Leave"/> at once and with every discovery
/// heartbeat until it is removed; the leader removes it through the log. Once the removal commits
/// the node is told with <see cref="Removed"/> (or learns it from the log), wipes its storage and
/// stops, which completes the call. If that takes longer than
/// <see cref="RaftTimingOptions.LeaveTimeout"/>, the node gives up leaving and the call fails.
/// </content>
internal sealed partial class RaftNode
{
    private readonly TimeSpan _leaveTimeout;
    private readonly List<TaskCompletionSource> _leaveWaiters = [];

    // Loop-owned: when the leave in progress gives up.
    private DateTimeOffset? _leaveDeadline;

    // Whether the node left while it was still discovering, with no cluster to be removed from.
    private volatile bool _leftUnjoined;

    /// <inheritdoc/>
    public Task LeaveAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        if (IsRemoved)
        {
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new LeaveRequest(completion)))
        {
            return IsRemoved ? Task.CompletedTask : Task.FromException(Stopped());
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    private async ValueTask StartLeaveAsync(LeaveRequest request, CancellationToken ct)
    {
        if (_incarnation.Length == 0)
        {
            // Still discovering: there is no cluster to leave, only an identity to give up.
            _leaveWaiters.Add(request.Completion);
            _leftUnjoined = true;
            return;
        }

        if (_machine.Configuration.Voters.Count == 1 && _machine.Configuration.IsVoter(Id))
        {
            request.Completion.TrySetException(new InvalidOperationException(
                "The node is the only voter of the cluster, so it cannot leave it. Dispose of it to stop it."));
            return;
        }

        _leaveWaiters.Add(request.Completion);
        if (_leaveDeadline is not null)
        {
            return;
        }

        _leaveDeadline = _time.GetUtcNow() + _leaveTimeout;
        LogLeaving(_logger, Id);
        await StepAsync(StartLeave.Instance, ct).ConfigureAwait(false);
        await BroadcastLeaveAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Broadcasts <see cref="Leave"/> while the node leaves, unless it leads (it hands leadership
    /// over or removes itself) or the leave timed out: then it gives up and fails the callers.
    /// Like every message, it waits for the latest term-and-vote write: the discovery round that a
    /// pending write holds sends it.
    /// </summary>
    private async ValueTask BroadcastLeaveAsync(CancellationToken ct)
    {
        if (_leaveDeadline is not { } deadline)
        {
            return;
        }

        if (_time.GetUtcNow() >= deadline)
        {
            _leaveDeadline = null;
            await StepAsync(StopLeave.Instance, ct).ConfigureAwait(false);
            LogLeaveTimedOut(_logger, Id, _leaveTimeout);
            foreach (var waiter in _leaveWaiters)
            {
                waiter.TrySetException(new TimeoutException(
                    $"The cluster did not remove the node within {_leaveTimeout}. The node gave up leaving and still runs as a member, unless a leader that heard it just before removes it in the next few seconds; call again, or dispose of it."));
            }

            _leaveWaiters.Clear();
            return;
        }

        if (_lastTermAndVoteWrite <= _durableWrite && _machine.Role != RaftRole.Leader)
        {
            await BroadcastAsync(new Leave(), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes the leave calls once the node is removed and wiped, or fails them when it stopped
    /// for another reason. Call only once the loop has stopped.
    /// </summary>
    private void FinishLeaveWaiters()
    {
        var left = Volatile.Read(ref _removed) != 0;
        foreach (var waiter in _leaveWaiters)
        {
            if (left)
            {
                waiter.TrySetResult();
            }
            else
            {
                waiter.TrySetException(Stopped());
            }
        }

        _leaveWaiters.Clear();
    }

    /// <summary>
    /// Hands a <see cref="Leave"/> to the loop if this node leads and the sender is of its
    /// incarnation. Runs on the transport's thread.
    /// </summary>
    private void OnLeaveHeard(Envelope envelope)
    {
        if (IsLeader && envelope.Incarnation.Length > 0 && envelope.Incarnation == Volatile.Read(ref _incarnation))
        {
            EnqueueInbound(envelope.Type, new LeaveHeard(envelope.From));
        }
    }

    [LoggerMessage(EventId = 2020, Level = LogLevel.Information, Message = "Node {Node} is leaving the cluster.")]
    private static partial void LogLeaving(ILogger logger, NodeId node);

    [LoggerMessage(EventId = 2021, Level = LogLevel.Warning, Message = "Node {Node} was not removed within {Timeout} and gave up leaving.")]
    private static partial void LogLeaveTimedOut(ILogger logger, NodeId node, TimeSpan timeout);

    [LoggerMessage(EventId = 2022, Level = LogLevel.Information, Message = "Node {Node} left while still discovering; it stops and wipes its storage.")]
    private static partial void LogLeftUnjoined(ILogger logger, NodeId node);

    private sealed record LeaveRequest(TaskCompletionSource Completion);
}
