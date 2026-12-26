using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Automatic and manual membership changes, and the <see cref="MembershipChanged"/> event. With
/// automatic membership the leader adds the nodes it hears on the control channel and promotes
/// them once caught up (<see cref="NodeHeard"/>). A request goes to the
/// loop, which steps the state machine with <see cref="ChangeMembership"/>; an accepted change
/// waits until the committed configuration shows it, and fails with
/// <see cref="NotLeaderException"/> if the node stops leading first.
/// </content>
internal sealed partial class RaftNode
{
    private readonly bool _autoMembership;
    private readonly List<MembershipWaiter> _membershipWaiters = [];
    private ClusterConfiguration _configuration;

    /// <inheritdoc/>
    public ClusterConfiguration Configuration => Volatile.Read(ref _configuration);

    /// <inheritdoc/>
    public event EventHandler<MembershipChangedEventArgs>? MembershipChanged;

    /// <inheritdoc/>
    public Task AddMemberAsync(NodeId node, CancellationToken cancellationToken = default) =>
        ChangeMembershipAsync(node, MembershipAction.AddVoter, cancellationToken);

    /// <inheritdoc/>
    public Task RemoveMemberAsync(NodeId node, CancellationToken cancellationToken = default) =>
        ChangeMembershipAsync(node, MembershipAction.Remove, cancellationToken);

    private Task ChangeMembershipAsync(NodeId node, MembershipAction action, CancellationToken cancellationToken)
    {
        if (node == default)
        {
            throw new ArgumentException("The node id must be valid.", nameof(node));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new MembershipRequest(node, action, completion)))
        {
            return Task.FromException(Stopped());
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    private async ValueTask ChangeMembershipAsync(MembershipRequest request, CancellationToken ct)
    {
        await StepAsync(new ChangeMembership(request.Node, request.Action), ct).ConfigureAwait(false);
        switch (_machine.LastMembershipOutcome)
        {
            case MembershipOutcome.Accepted:
                _membershipWaiters.Add(new MembershipWaiter(request.Node, request.Action, request.Completion));
                CheckMembershipWaiters();
                break;
            case MembershipOutcome.ChangeInProgress:
                request.Completion.TrySetException(new MembershipChangeInProgressException(
                    "The leader is still committing another membership change or the first entry of its term, or is handing over leadership. Try again once that is done."));
                break;
            case MembershipOutcome.Tombstoned:
                request.Completion.TrySetException(new InvalidOperationException($"Node {request.Node} was removed from the cluster before, and removed ids never return."));
                break;
            case MembershipOutcome.LastVoter:
                request.Completion.TrySetException(new InvalidOperationException($"Node {request.Node} is the only voter and cannot be removed."));
                break;
            default:
                request.Completion.TrySetException(NotLeader(_machine.Leader));
                break;
        }
    }

    /// <summary>
    /// Has the leader step <see cref="NodeHeard"/> for a discovery message that may need it: one
    /// from a node whose removal committed, which it answers with <see cref="Removed"/>, or, with
    /// automatic membership, from a node that is discovering (empty incarnation) or of this
    /// cluster's incarnation: a member, whose last-seen time it updates, or a node it may add. A node of another
    /// incarnation formed a cluster of its own, which only split-bootstrap detection may merge.
    /// Runs on the transport's thread.
    /// </summary>
    private void OnNodeHeard(Envelope envelope)
    {
        if (!IsLeader)
        {
            return;
        }

        var from = envelope.From;
        var tombstoned = Volatile.Read(ref _tombstones).Contains(from);
        var heard = _autoMembership
            && (envelope.Incarnation.Length == 0 || envelope.Incarnation == _incarnation);
        if (tombstoned || heard)
        {
            EnqueueInbound(envelope.Type, new NodeHeard(from));
        }
    }

    /// <summary>
    /// Publishes the configuration in effect if a step changed it, and completes the membership
    /// changes the committed configuration now shows. Once the node no longer leads, the changes
    /// still waiting fail: it can no longer tell whether they will commit.
    /// </summary>
    private void TrackConfiguration()
    {
        var current = _machine.Configuration;
        var previous = _configuration;
        if (!ReferenceEquals(current, previous))
        {
            Volatile.Write(ref _configuration, current);
            LogConfigurationChanged(_logger, Id, current);
            var args = new MembershipChangedEventArgs(previous, current, _machine.CurrentTerm);
            _dispatcher.Raise(() => MembershipChanged?.Invoke(this, args));
        }

        Volatile.Write(ref _degraded, _machine.IsDegraded);
        CheckMembershipWaiters();
    }

    private void CheckMembershipWaiters()
    {
        if (_membershipWaiters.Count == 0)
        {
            return;
        }

        var committed = _machine.CommittedConfiguration;
        var leading = _machine.Role == RaftRole.Leader;
        _membershipWaiters.RemoveAll(waiter =>
        {
            var done = waiter.Action == MembershipAction.AddVoter
                ? committed.IsVoter(waiter.Node)
                : !committed.IsMember(waiter.Node);
            if (done)
            {
                waiter.Completion.TrySetResult();
            }
            else if (!leading)
            {
                waiter.Completion.TrySetException(new NotLeaderException(
                    $"This node stopped leading before the membership change of node {waiter.Node} committed. It may or may not take effect; call again on the new leader."));
            }

            return done || !leading;
        });
    }

    /// <summary>
    /// Fails the membership changes still waiting. Call only once the loop has stopped.
    /// </summary>
    private void FailMembershipWaiters()
    {
        foreach (var waiter in _membershipWaiters)
        {
            waiter.Completion.TrySetException(Stopped());
        }

        _membershipWaiters.Clear();
    }

    [LoggerMessage(EventId = 2010, Level = LogLevel.Information, Message = "Node {Node} now uses configuration: {Configuration}.")]
    private static partial void LogConfigurationChanged(ILogger logger, NodeId node, ClusterConfiguration configuration);

    private sealed record MembershipRequest(NodeId Node, MembershipAction Action, TaskCompletionSource Completion);

    private sealed record MembershipWaiter(NodeId Node, MembershipAction Action, TaskCompletionSource Completion);
}
