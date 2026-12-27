using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Split-bootstrap detection. Leaders broadcast their incarnation and its set in every discovery
/// heartbeat. A node that hears the leader of another incarnation of its cluster name, whose set
/// sorts before its own (<see cref="NodeIdSetComparer"/>), belongs to the cluster that gives way:
/// <list type="bullet">
/// <item>Its leader appends a <see cref="LogEntryKind.Dissolve"/> entry, unless a rejected one already
/// recorded that incarnation, and holds new proposals until the entry is applied.</item>
/// <item>Every member decides at the entry's log position when it applies it (<see cref="Applier"/>):
/// with no application command applied before it, the member gives up its identity (wipes its
/// storage and stops, like a removed node) so that the host starts a new node that joins the other
/// cluster; otherwise the entry records the split, the cluster keeps running, and the node reports
/// the split in <see cref="RaftNodeStatus.SplitBootstrapIncarnations"/>.</item>
/// <item>A member that cannot learn the committed entry any more, because its peers wiped, gives up its
/// identity on its own once it has had no leader of its own incarnation for
/// <see cref="RaftTimingOptions.StaleNodeTimeout"/>, if it applied no application command, holds
/// none in its log (applied or not) and holds no recorded split.</item>
/// <item>A member in that position that keeps its identity, because it may hold data, can't tell
/// on its own whether its cluster dissolved or still runs cut off from it, so it reports the split
/// in <see cref="RaftNodeStatus.SplitBootstrapIncarnations"/> until it hears a leader of its own
/// incarnation again; an operator resolves it.</item>
/// </list>
/// </content>
internal sealed partial class RaftNode
{
    private const string DissolvedMessage =
        "The node's cluster formed beside another cluster of the same name and held no data, so it dissolved: the node wiped its storage and stopped. Start a new node, with a new id, to join the other cluster.";

    // How many other clusters a leader records at most. The records go into every snapshot, whose
    // split-bootstrap block has a size limit, and a client that forges announcements could add them without end.
    internal const int MaxRecordedSplits = 64;

    // The last time the node knew of a leader of its own incarnation, in UTC ticks; written from
    // the transport's thread and the loop.
    private long _ownLeaderSeen;

    // The incarnation of the other cluster that a member cut off from its own leader reports,
    // because it keeps its identity and can't learn the decision; null while it has a leader.
    // Written by the loop, cleared from any thread when a leader of its own is heard.
    private volatile string? _undecidedSplit;

    // The index of the last Dissolve entry the applier decided. Loop-owned.
    private long _lastDissolveDecided;

    // Whether the node gives up its identity after a split bootstrap. Written by the loop before it stops.
    private volatile bool _dissolved;

    /// <summary>
    /// Gets whether the node gave up its identity after a split bootstrap, and stopped.
    /// </summary>
    internal bool IsDissolved => _dissolved && IsRemoved;

    /// <summary>
    /// Gets whether proposals wait on the leader: leadership is handed over (dissertation §3.10),
    /// or a <see cref="LogEntryKind.Dissolve"/> entry in its log is not decided yet.
    /// </summary>
    private bool ProposalsPaused => _machine.TransferTarget is not null || DissolvePending;

    /// <summary>
    /// Gets whether the log holds a <see cref="LogEntryKind.Dissolve"/> entry the applier has not decided yet.
    /// </summary>
    private bool DissolvePending => _machine.LastDissolveIndex > _lastDissolveDecided;

    /// <summary>
    /// Notes a leader of the node's own incarnation, heard now. Runs on any thread.
    /// </summary>
    private void NoteOwnLeader()
    {
        Volatile.Write(ref _ownLeaderSeen, _time.GetUtcNow().UtcTicks);
        _undecidedSplit = null;
    }

    /// <summary>
    /// Gets the incarnations of the other clusters this node reports a split from: those a
    /// rejected <see cref="LogEntryKind.Dissolve"/> recorded, and the one a member cut off from its
    /// own leader for <see cref="RaftTimingOptions.StaleNodeTimeout"/> heard but could not decide.
    /// </summary>
    private ImmutableSortedSet<string> SplitBootstrapIncarnations(RaftRole role)
    {
        var recorded = _applier.SplitState.Recorded;
        var lastLeader = new DateTimeOffset(Volatile.Read(ref _ownLeaderSeen), TimeSpan.Zero);
        return role != RaftRole.Leader && _undecidedSplit is { } undecided && _time.GetUtcNow() - lastLeader >= _staleNodeTimeout
            ? recorded.Add(undecided)
            : recorded;
    }

    /// <summary>
    /// Looks at a discovery heartbeat for split bootstrap: notes a leader of the node's own
    /// incarnation, and hands the loop the leader of another incarnation whose set sorts before the
    /// node's own. Runs on the transport's thread.
    /// </summary>
    private void ObserveSplitBootstrap(Envelope envelope)
    {
        if (envelope.Body is not Heartbeat { IsLeader: true } heartbeat)
        {
            return;
        }

        var own = Volatile.Read(ref _incarnation);
        if (own.Length == 0 || envelope.Incarnation.Length == 0)
        {
            return;
        }

        if (envelope.Incarnation == own)
        {
            NoteOwnLeader();
            return;
        }

        // The set must be the one the incarnation names, and the one this cluster gives way to.
        var set = heartbeat.IncarnationSet;
        if (set.IsEmpty || BootstrapHandshake.IncarnationOf(set) != envelope.Incarnation
            || NodeIdSetComparer.Instance.Compare(set, Volatile.Read(ref _incarnationSet)) >= 0)
        {
            return;
        }

        EnqueueInbound(envelope.Type, new OtherClusterHeard(envelope.From, envelope.Incarnation, set));
    }

    /// <summary>
    /// The node heard the leader of a cluster this one gives way to. A leader appends a
    /// <see cref="LogEntryKind.Dissolve"/> entry; a node that has had no leader of its own for
    /// <see cref="RaftTimingOptions.StaleNodeTimeout"/> and holds no data gives up its identity.
    /// </summary>
    private async ValueTask OnOtherClusterHeardAsync(OtherClusterHeard heard, CancellationToken ct)
    {
        if (_incarnation.Length == 0 || heard.Incarnation == _incarnation)
        {
            return;
        }

        var split = _applier.SplitState;
        if (_machine.Role == RaftRole.Leader)
        {
            NoteOwnLeader();
            if (split.Recorded.Contains(heard.Incarnation) || split.Recorded.Count >= MaxRecordedSplits || DissolvePending || _machine.TransferTarget is not null)
            {
                return;
            }

            LogSplitDetected(_logger, Id, _incarnation, heard.Incarnation, heard.Leader);
            await StepAsync(new AppendDissolve(heard.Incarnation), ct).ConfigureAwait(false);
            return;
        }

        // A member that missed the committed Dissolve: its peers wiped, so nobody can send it. A
        // command in its log counts as data even if it is not applied yet: after a restart the node
        // does not know the commit index, and its cluster may have committed the command.
        var lastLeader = new DateTimeOffset(Volatile.Read(ref _ownLeaderSeen), TimeSpan.Zero);
        if (_time.GetUtcNow() - lastLeader < _staleNodeTimeout || split.Recorded.Contains(heard.Incarnation))
        {
            return;
        }

        if (!split.CommandApplied && split.Recorded.IsEmpty && !LogHoldsCommand())
        {
            LogOrphaned(_logger, Id, _incarnation, heard.Incarnation, _staleNodeTimeout);
            _dissolved = true;
            return;
        }

        // It may hold data, so it keeps its identity, but it can't tell whether its cluster still
        // runs (cut off from it) or dissolved without it: it reports the split until its own
        // leader is back, so that the split never goes unreported.
        if (_undecidedSplit != heard.Incarnation)
        {
            LogSplitUndecided(_logger, Id, _incarnation, _staleNodeTimeout, heard.Incarnation);
            _undecidedSplit = heard.Incarnation;
        }
    }

    /// <summary>
    /// Gets whether the log holds a <see cref="LogEntryKind.Command"/> entry after its base,
    /// committed or not. Runs on the loop.
    /// </summary>
    private bool LogHoldsCommand()
    {
        var log = _machine.Log;
        for (var index = log.FirstIndex; index <= log.LastIndex; index++)
        {
            if (log[index].Kind == LogEntryKind.Command)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The applier decided a <see cref="LogEntryKind.Dissolve"/> entry: the node gives up its
    /// identity, or reports the split and lets the proposals that waited go on.
    /// </summary>
    private void OnDissolveDecided(DissolveDecision decision)
    {
        _lastDissolveDecided = Math.Max(_lastDissolveDecided, decision.Index);
        if (decision.Dissolved)
        {
            LogDissolving(_logger, Id, _incarnation, decision.OtherIncarnation, decision.Index);
            _dissolved = true;
        }
        else
        {
            LogSplitBootstrap(_logger, Id, _incarnation, decision.OtherIncarnation, decision.Index);
        }
    }

    [LoggerMessage(EventId = 2016, Level = LogLevel.Warning, Message = "Node {Node} leads cluster incarnation {Incarnation} and hears leader {Leader} of incarnation {Other} of the same cluster name (split bootstrap); it appends Dissolve and holds new proposals until that entry is decided.")]
    private static partial void LogSplitDetected(ILogger logger, NodeId node, string incarnation, string other, NodeId leader);

    [LoggerMessage(EventId = 2017, Level = LogLevel.Error, Message = "SplitBootstrap: node {Node} of cluster incarnation {Incarnation} applied Dissolve entry {Index} for incarnation {Other}, but application commands were applied before it, so the cluster keeps running beside the other one. Merge them by hand.")]
    private static partial void LogSplitBootstrap(ILogger logger, NodeId node, string incarnation, string other, long index);

    [LoggerMessage(EventId = 2018, Level = LogLevel.Warning, Message = "Node {Node} of cluster incarnation {Incarnation} applied Dissolve entry {Index} with no application command before it: the cluster dissolves to join incarnation {Other}; the node stops and wipes its storage.")]
    private static partial void LogDissolving(ILogger logger, NodeId node, string incarnation, string other, long index);

    [LoggerMessage(EventId = 2019, Level = LogLevel.Warning, Message = "Node {Node} of cluster incarnation {Incarnation} has had no leader for {Timeout} while it hears the leader of incarnation {Other}, which its cluster gives way to, and holds no data: it gives up its identity, stops and wipes its storage.")]
    private static partial void LogOrphaned(ILogger logger, NodeId node, string incarnation, string other, TimeSpan timeout);

    [LoggerMessage(EventId = 2023, Level = LogLevel.Error, Message = "SplitBootstrap: node {Node} of cluster incarnation {Incarnation} has had no leader for {Timeout} while it hears the leader of incarnation {Other}, which its cluster gives way to. It may hold data, so it keeps its identity, but it can't learn whether its cluster dissolved: it reports the split until a leader of its own incarnation is back. If its cluster is gone, wipe the node so that it joins the other cluster.")]
    private static partial void LogSplitUndecided(ILogger logger, NodeId node, string incarnation, TimeSpan timeout, string other);

    private sealed record OtherClusterHeard(NodeId Leader, string Incarnation, ImmutableSortedSet<NodeId> Set);
}
