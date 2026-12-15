using System.Diagnostics;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <summary>
/// Proposal forwarding: a node that is not the leader sends a proposal to the leader it knows
/// (<see cref="ForwardProposal"/>), and the leader answers once its state machine applied it
/// (<see cref="ForwardProposalResult"/>).
/// </summary>
/// <remarks>
/// <para>
/// All forwarding state belongs to the event loop. A forwarded proposal waits in
/// <see cref="_forwards"/> until the leader answers, another leader becomes known, the term moves
/// on, or the RPC message TTL (2 × max election timeout) passes; the last three report its outcome
/// as unknown, since the forward or its answer may be lost, or still be applied. A pre-vote keeps
/// the term, so it keeps the forwards too: the leader may still be alive and answer them.
/// </para>
/// <para>
/// Every proposal carries the <see cref="ProposalId"/> and the client's floor that the node's
/// <see cref="ProposalClient"/> gave its attempt. The leader appends every forward it receives, duplicates too:
/// replicated client sessions skip a copy when it applies, and answer it with the outcome of the
/// first apply.
/// </para>
/// </remarks>
internal sealed partial class RaftNode
{
    private readonly Dictionary<ProposalId, PendingForward> _forwards = [];

    /// <summary>
    /// Gets how many forwarded proposals wait for the leader's answer, for tests. Read it only
    /// while the node is idle.
    /// </summary>
    internal int PendingForwardCount => _forwards.Count;

    private async ValueTask ForwardAsync(ProposeRequest request, NodeId leader, CancellationToken ct)
    {
        var header = request.Header;
        var id = header.Id;
        if (_forwards.TryGetValue(id, out var waiting))
        {
            // A retry of a proposal whose forward still waits for its answer, or a second copy of a
            // forwarded proposal, both paused by a transfer: the forward in flight carries it, and
            // this copy gets the same outcome.
            Mirror(waiting.Completion.Task, request.Completion);
            return;
        }

        var expiry = new CancellationTokenSource(_forwardTimeout, _time);
        _forwards.Add(id, new PendingForward(leader, _machine.CurrentTerm, request.Completion, expiry));
        expiry.Token.Register(
            static state =>
            {
                var (node, expired) = ((RaftNode, ProposalId))state!;
                node.Enqueue(new ForwardExpired(expired));
            },
            (this, id));

        request.Activity?.AddEvent(new ActivityEvent("raftmq.forwarded", tags: new ActivityTagsCollection
        {
            { "raftmq.leader", leader.ToString() },
        }));
        var body = new ForwardProposal(id, header.AckedUpTo, request.Command);
        await DispatchAsync(new OutboundMessage(leader, _machine.CurrentTerm, body), ct).ConfigureAwait(false);
    }

    private async ValueTask OnForwardingMessageAsync(ReceivedMessage message, CancellationToken ct)
    {
        switch (message.Body)
        {
            case ForwardProposal proposal:
                await AcceptForwardAsync(message.From, proposal, ct).ConfigureAwait(false);
                break;
            case ForwardProposalResult result:
                CompleteForward(message.From, result);
                break;
        }
    }

    /// <summary>
    /// On the leader: proposes a forwarded command as its own, and answers once it is applied.
    /// </summary>
    private async ValueTask AcceptForwardAsync(NodeId from, ForwardProposal proposal, CancellationToken ct)
    {
        if (_machine.Role != RaftRole.Leader)
        {
            await AnswerAsync(from, proposal.ProposalId, ForwardProposalStatus.NotLeader, default, _machine.Leader, ct).ConfigureAwait(false);
            return;
        }

        if (!FitsOneBatch(proposal.Command.Length))
        {
            await AnswerAsync(from, proposal.ProposalId, ForwardProposalStatus.Rejected, default, null, ct).ConfigureAwait(false);
            return;
        }

        // The leader's side is a trace of its own: the forward carries no trace context.
        var activity = StartProposalActivity(RaftTelemetry.ForwardedProposeActivity, ActivityKind.Server, proposal.ProposalId, proposal.Command.Length, root: true);
        activity?.SetTag("raftmq.proposal.from", from.ToString());
        var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = completion.Task.ContinueWith(
            static (outcome, state) =>
            {
                var (node, to, id, activity) = ((RaftNode, NodeId, ProposalId, Activity?))state!;
                var error = outcome.Exception?.InnerException;
                RaftTelemetry.Stop(activity, RaftTelemetry.Outcome(error), error);
                node.Enqueue(new ForwardReply(to, id, outcome));
            },
            (this, from, proposal.ProposalId, activity),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // During a leadership transfer, or while a Dissolve entry is undecided, it waits like a local
        // proposal: then it is proposed here, or forwarded to the new leader, or answered NotLeader.
        if (ProposalsPaused)
        {
            _pausedProposals.Add(new ProposeRequest(proposal.Command, completion, new ProposalHeader(proposal.ProposalId, proposal.AckedUpTo), activity));
            return;
        }

        var payload = new ProposalHeader(proposal.ProposalId, proposal.AckedUpTo).Prepend(proposal.Command.Span);
        await StepAsync(new Propose(LogEntryKind.Command, payload), ct, completion, activity).ConfigureAwait(false);
    }

    /// <summary>
    /// On the leader: answers a forwarded proposal with its outcome.
    /// </summary>
    private ValueTask ReplyAsync(ForwardReply reply, CancellationToken ct)
    {
        var outcome = reply.Outcome;
        if (outcome.IsCompletedSuccessfully)
        {
            return AnswerAsync(reply.To, reply.Id, ForwardProposalStatus.Applied, outcome.Result, null, ct);
        }

        return outcome.Exception?.InnerException switch
        {
            NotLeaderException notLeader => AnswerAsync(reply.To, reply.Id, ForwardProposalStatus.NotLeader, default, notLeader.LeaderId, ct),
            ProposalOutcomeUnknownException or null => AnswerAsync(reply.To, reply.Id, ForwardProposalStatus.Rejected, default, null, ct),
            var failure => AnswerAsync(reply.To, reply.Id, ForwardProposalStatus.Failed, ApplyFailure.Describe(failure), null, ct),
        };
    }

    private ValueTask AnswerAsync(NodeId to, ProposalId id, ForwardProposalStatus status, ReadOnlyMemory<byte> result, NodeId? leader, CancellationToken ct) =>
        DispatchAsync(new OutboundMessage(to, _machine.CurrentTerm, new ForwardProposalResult(id, status, result, leader)), ct);

    /// <summary>
    /// On the forwarding node: completes a forwarded proposal with the leader's answer. An answer
    /// from another node than the one the proposal went to, or for no waiting proposal, is ignored.
    /// </summary>
    private void CompleteForward(NodeId from, ForwardProposalResult result)
    {
        if (!_forwards.TryGetValue(result.ProposalId, out var pending) || pending.Leader != from)
        {
            return;
        }

        _forwards.Remove(result.ProposalId);
        pending.Expiry.Dispose();
        var completion = pending.Completion;
        switch (result.Status)
        {
            case ForwardProposalStatus.Applied:
                completion.TrySetResult(result.Result);
                break;
            case ForwardProposalStatus.NotLeader:
                completion.TrySetException(NotLeader(result.LeaderId));
                break;
            case ForwardProposalStatus.Failed:
                completion.TrySetException(ApplyFailure.ToException(result.Result));
                break;
            default:
                completion.TrySetException(new ProposalOutcomeUnknownException(
                    "The leader rejected the forwarded command or lost its entry: it may or may not be applied."));
                break;
        }
    }

    private void ExpireForward(ProposalId id)
    {
        if (_forwards.Remove(id, out var pending))
        {
            pending.Expiry.Dispose();
            pending.Completion.TrySetException(new ProposalOutcomeUnknownException(
                $"The leader did not answer the forwarded command within {_forwardTimeout}: it may or may not be applied."));
        }
    }

    /// <summary>
    /// After a status change, reports as of unknown outcome the forwarded proposals whose leader
    /// is not <paramref name="leader"/> any more: another leader is known, or no leader is known
    /// and the term moved on. A pre-vote clears the leader in the same term; its forwards wait,
    /// since the leader may still answer them, and the TTL still bounds how long.
    /// </summary>
    private void FailStaleForwards(NodeId? leader, long term) =>
        FailForwards(f => f.Leader != leader && (leader is not null || f.Term != term));

    /// <summary>
    /// After a stop, reports every forwarded proposal as of unknown outcome.
    /// </summary>
    private void FailAllForwards() => FailForwards(static _ => true);

    private void FailForwards(Func<PendingForward, bool> stale)
    {
        if (_forwards.Count == 0)
        {
            return;
        }

        foreach (var (id, pending) in _forwards.Where(f => stale(f.Value)).ToList())
        {
            _forwards.Remove(id);
            pending.Expiry.Dispose();
            pending.Completion.TrySetException(new ProposalOutcomeUnknownException(
                "The leader the command was forwarded to is no longer the known leader: it may or may not be applied."));
        }
    }

    private static void Mirror(Task<ReadOnlyMemory<byte>> source, TaskCompletionSource<ReadOnlyMemory<byte>> target) =>
        _ = source.ContinueWith(
            static (outcome, state) =>
            {
                var copy = (TaskCompletionSource<ReadOnlyMemory<byte>>)state!;
                if (outcome.IsCompletedSuccessfully)
                {
                    copy.TrySetResult(outcome.Result);
                }
                else
                {
                    copy.TrySetException(outcome.Exception!.InnerExceptions);
                }
            },
            target,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private sealed record PendingForward(NodeId Leader, long Term, TaskCompletionSource<ReadOnlyMemory<byte>> Completion, CancellationTokenSource Expiry);

    private sealed record ForwardReply(NodeId To, ProposalId Id, Task<ReadOnlyMemory<byte>> Outcome);

    private sealed record ForwardExpired(ProposalId Id);
}
