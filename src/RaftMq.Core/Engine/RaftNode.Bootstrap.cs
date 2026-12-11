using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <content>
/// The <c>ExpectInitialMembers(n)</c> bootstrap of a node that starts with no stored configuration:
/// the loop feeds what it hears on the control channel to the <see cref="BootstrapHandshake"/> and
/// carries out its decisions. A lock is stored before it is broadcast; a committed or joined
/// configuration is stored before the node takes its incarnation and handles any Raft message.
/// A node that gives up its identity stops and wipes its storage like a removed node.
/// </content>
internal sealed partial class RaftNode
{
    private const string AbandonedMessage =
        "The node locked a bootstrap set that did not form a cluster in time: it wiped its storage and stopped. Start a new node, with a new id, to try again.";

    // Loop-owned; null once the node has a configuration.
    private BootstrapHandshake? _handshake;

    // 1 while the handshake runs, for the transport's thread.
    private int _bootstrapping;

    // The set this node locked (repeated in every heartbeat), and the first configuration whose hash
    // is its incarnation. Both are empty until known. Written by the loop; the transport's thread
    // reads the second.
    private ImmutableSortedSet<NodeId> _lockedSet;
    private ImmutableSortedSet<NodeId> _incarnationSet;

    // Whether the node gave up its identity. Written by the loop before it stops.
    private volatile bool _abandoned;

    /// <summary>
    /// Gets whether the node gave up its identity after its bootstrap timed out, and stopped.
    /// </summary>
    internal bool IsAbandoned => _abandoned && IsRemoved;

    /// <summary>
    /// Gets whether the node still runs the bootstrap handshake: it has no configuration yet.
    /// </summary>
    internal bool IsBootstrapping => Volatile.Read(ref _bootstrapping) != 0;

    /// <summary>
    /// Hands a control-channel message to the loop while the handshake runs. Runs on the transport's thread.
    /// </summary>
    private void ObserveBootstrap(Envelope envelope)
    {
        if (!IsBootstrapping)
        {
            return;
        }

        if (Interlocked.Increment(ref _queuedMessages) > InboundCapacity)
        {
            Interlocked.Decrement(ref _queuedMessages);
            Interlocked.Increment(ref _droppedMessages);
            return;
        }

        if (!Enqueue(new BootstrapMessage(envelope)))
        {
            Interlocked.Decrement(ref _queuedMessages);
        }
    }

    private void OnBootstrapMessage(Envelope envelope)
    {
        if (_handshake is not { } handshake)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var decision = envelope.Body switch
        {
            Announce announce => handshake.Observe(envelope.From, envelope.Incarnation, false, announce.ProposedSet, [], [], now),
            Heartbeat heartbeat => handshake.Observe(
                envelope.From, envelope.Incarnation, heartbeat.IsLeader, heartbeat.ProposedSet, heartbeat.LockedSet, heartbeat.IncarnationSet, now),
            BootstrapLock locked => handshake.ObserveLock(envelope.From, locked.Set, now),
            _ => BootstrapDecision.None,
        };
        Act(decision);
    }

    private void TickBootstrap()
    {
        if (_handshake is { } handshake)
        {
            Act(handshake.Tick(_time.GetUtcNow()));
        }
    }

    private void Act(BootstrapDecision decision)
    {
        switch (decision)
        {
            case LockSet locking:
                LogLocking(_logger, Id, locking.Set);
                _writer.Enqueue(new StorageWrite(++_lastWrite, null, null, BootstrapLock: locking.Set));
                break;
            case CommitSet commit:
                StoreConfiguration(commit.Set, commit.Incarnation);
                break;
            case JoinCluster join:
                StoreConfiguration(join.Set, join.Incarnation);
                break;
            case AbandonIdentity:
                _abandoned = true;
                break;
        }
    }

    /// <summary>
    /// Stores the first configuration; the node takes it once the write completes.
    /// </summary>
    private void StoreConfiguration(ImmutableSortedSet<NodeId> voters, string incarnation)
    {
        var configuration = new PersistedConfiguration(incarnation, new ClusterConfiguration(voters, [], []));
        _writer.Enqueue(new StorageWrite(++_lastWrite, null, null, Configuration: configuration));
    }

    private async ValueTask OnBootstrapWriteCompletedAsync(StorageWrite write, CancellationToken ct)
    {
        if (write.BootstrapLock is { } locked && _handshake is { } handshake)
        {
            _lockedSet = locked;
            var decision = handshake.LockPersisted(_time.GetUtcNow());
            await BroadcastAsync(new BootstrapLock(locked), ct).ConfigureAwait(false);
            Act(decision);
        }

        if (write.Configuration is { } persisted)
        {
            var joined = !persisted.Configuration.IsVoter(Id);
            _handshake = null;
            Volatile.Write(ref _bootstrapping, 0);
            Volatile.Write(ref _incarnationSet, persisted.Configuration.Voters);
            NoteOwnLeader();
            Volatile.Write(ref _incarnation, persisted.Incarnation);
            LogBootstrapped(_logger, Id, joined ? "joined" : "formed", persisted.Configuration, persisted.Incarnation);
            _applier.Initialize(persisted.Configuration);
            await StepAsync(new InitializeConfiguration(persisted.Configuration), ct).ConfigureAwait(false);
            TrackConfiguration();
        }
    }

    [LoggerMessage(EventId = 2013, Level = LogLevel.Information, Message = "Node {Node} locks bootstrap set {Set}.")]
    private static partial void LogLocking(ILogger logger, NodeId node, ImmutableSortedSet<NodeId> set);

    [LoggerMessage(EventId = 2014, Level = LogLevel.Information, Message = "Node {Node} {Action} the cluster {Configuration}, incarnation {Incarnation}.")]
    private static partial void LogBootstrapped(ILogger logger, NodeId node, string action, ClusterConfiguration configuration, string incarnation);

    [LoggerMessage(EventId = 2015, Level = LogLevel.Warning, Message = "Node {Node} locked bootstrap set {Set} but it did not form a cluster in time; the node stops and wipes its storage.")]
    private static partial void LogAbandoned(ILogger logger, NodeId node, ImmutableSortedSet<NodeId>? set);

    private sealed record BootstrapMessage(Envelope Envelope);
}
