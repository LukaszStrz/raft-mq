using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Removal from the cluster. Once a node's removal commits it is tombstoned for good: the state
/// machine answers its messages with <see cref="Removed"/>, and so does the leader when it hears the
/// node's discovery messages (a removed learner never sends Raft messages; see <see cref="NodeHeard"/>). A node that gets
/// <see cref="Removed"/>, or learns that its own removal committed, stops like a node whose loop
/// failed, and then wipes its storage, so nothing of its identity can come back.
/// </content>
internal sealed partial class RaftNode
{
    private const string RemovedMessage =
        "The node was removed from the cluster: it wiped its storage and stopped. Start a new node, with a new id, to rejoin.";

    private const string LeftUnjoinedMessage =
        "The node left before it joined a cluster: it wiped its storage and stopped. Start a new node, with a new id, to rejoin.";

    // The ids the committed configuration tombstones, for the transport's thread.
    private ImmutableSortedSet<NodeId> _tombstones;
    private int _removed;

    /// <summary>
    /// Gets whether the node was removed from the cluster and stopped.
    /// </summary>
    internal bool IsRemoved => Volatile.Read(ref _removed) != 0;

    /// <summary>
    /// Gets whether the loop must stop and wipe the storage: the node was removed, or gave up its
    /// identity after a bootstrap that timed out or a split bootstrap.
    /// </summary>
    private bool MustWipe => _machine.IsRemoved || _abandoned || _dissolved || _leftUnjoined;

    /// <summary>
    /// Stops the node after its removal: refuses further inputs, fails what waits, stops the
    /// transport, the applier and the storage writer, and wipes the storage. Runs on the loop, which
    /// ends after it.
    /// </summary>
    private async Task StopRemovedAsync()
    {
        if (_abandoned)
        {
            LogAbandoned(_logger, Id, _handshake?.Lock);
        }
        else if (_leftUnjoined)
        {
            LogLeftUnjoined(_logger, Id);
        }
        else if (!_dissolved)
        {
            LogRemoved(_logger, Id);
        }

        Volatile.Write(ref _removed, 1);
        _events.Writer.TryComplete();
        _held.Clear();
        Publish(new RaftStatus(RaftRole.Follower, _machine.CurrentTerm, null));
        FailQueuedProposals();
        FailReads();
        FailForwards(null);
        FailMembershipWaiters();
        await DisposeQuietlyAsync(_transport).ConfigureAwait(false);
        await _applier.DisposeAsync().ConfigureAwait(false);
        await _writer.DisposeAsync().ConfigureAwait(false);
        await _storage.WipeAsync(CancellationToken.None).ConfigureAwait(false);
        LogWiped(_logger, Id);
        FinishLeaveWaiters();
    }

    [LoggerMessage(EventId = 2011, Level = LogLevel.Warning, Message = "Node {Node} was removed from the cluster; it stops and wipes its storage.")]
    private static partial void LogRemoved(ILogger logger, NodeId node);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Information, Message = "Node {Node} wiped its storage.")]
    private static partial void LogWiped(ILogger logger, NodeId node);
}
