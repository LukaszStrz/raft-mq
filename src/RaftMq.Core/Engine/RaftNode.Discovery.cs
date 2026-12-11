using System.Collections.Immutable;
using System.Reflection;
using Microsoft.Extensions.Logging;
using RaftMq.Discovery;
using RaftMq.Messages;

namespace RaftMq.Engine;

/// <summary>
/// Discovery: the node's <see cref="Announce"/> and periodic <see cref="Heartbeat"/> on the control
/// channel, and the table of the nodes it hears there.
/// </summary>
internal sealed partial class RaftNode
{
    private static readonly string LibraryVersion =
        typeof(RaftNode).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    private readonly DiscoveryTable _discovery;
    private readonly ITimer _discoveryTimer;
    private readonly TimeSpan _discoveryInterval;
    private readonly DateTimeOffset _startedAt;
    private readonly ImmutableDictionary<string, string> _metadata;

    // 1 while an Announce is due with the next discovery heartbeat: on start, and after hearing a
    // node this one did not know, so that it learns this node's metadata even if it missed the first.
    private int _announcePending = 1;

    // Whether a discovery round waits for a term-and-vote write. Used only by the loop.
    private bool _discoveryHeld;

    /// <inheritdoc/>
    public IReadOnlyList<DiscoveredNode> DiscoveredNodes => _discovery.Nodes;

    /// <summary>
    /// Sends the first <see cref="Announce"/> and heartbeat at once, then a heartbeat every
    /// discovery interval. Call once the transport has started.
    /// </summary>
    private void StartDiscovery()
    {
        Enqueue(DiscoveryTick.Instance);
        _discoveryTimer.Change(_discoveryInterval, _discoveryInterval);
    }

    /// <summary>
    /// Records a discovery message from another node. Runs on the transport's thread.
    /// </summary>
    private void ObserveDiscovery(Envelope envelope)
    {
        if (_discovery.Observe(envelope))
        {
            Volatile.Write(ref _announcePending, 1);
        }
    }

    /// <summary>
    /// Broadcasts the pending <see cref="Announce"/>, if any, and a <see cref="Heartbeat"/>.
    /// </summary>
    /// <remarks>
    /// Like every message, these reveal the node's term, so they wait for the latest term-and-vote
    /// write: while one is pending the round is held, and goes out once the write completes.
    /// </remarks>
    private async ValueTask BroadcastDiscoveryAsync(CancellationToken ct)
    {
        if (_lastTermAndVoteWrite > _durableWrite)
        {
            _discoveryHeld = true;
            return;
        }

        _discoveryHeld = false;

        if (Interlocked.Exchange(ref _announcePending, 0) == 1
            && !await BroadcastAsync(new Announce(LibraryVersion, _startedAt, _metadata, Proposal), ct).ConfigureAwait(false))
        {
            // A heartbeat carries no metadata, so only another Announce repairs this one.
            Volatile.Write(ref _announcePending, 1);
        }

        var heartbeat = new Heartbeat(_machine.Role == RaftRole.Leader, Proposal, _lockedSet, _incarnationSet);
        await BroadcastAsync(heartbeat, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the bootstrap set the node proposes, empty once it has a configuration.
    /// </summary>
    private ImmutableSortedSet<NodeId> Proposal => _handshake?.Proposal ?? [];

    /// <summary>
    /// Sends the discovery round a storage write held, once that write is complete.
    /// </summary>
    private ValueTask SendHeldDiscoveryAsync(CancellationToken ct) =>
        _discoveryHeld ? BroadcastDiscoveryAsync(ct) : default;

    /// <summary>
    /// Broadcasts <paramref name="body"/>, and returns whether the transport accepted it.
    /// </summary>
    private async ValueTask<bool> BroadcastAsync(MessageBody body, CancellationToken ct)
    {
        var envelope = new Envelope(ProtocolVersion.Current, _clusterName, Id, null, _machine.CurrentTerm, _incarnation, body);
        try
        {
            await _transport.BroadcastAsync(_serializer.Serialize(envelope), ct).ConfigureAwait(false);
            CountSent(envelope);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The next round repeats a heartbeat; the caller retries a failed Announce.
            LogBroadcastFailed(_logger, ex, envelope.Type);
            CountDropped(envelope.Type, "send_failed");
            return false;
        }
    }

    [LoggerMessage(EventId = 2005, Level = LogLevel.Debug, Message = "Broadcasting {Type} failed.")]
    private static partial void LogBroadcastFailed(ILogger logger, Exception exception, MessageType type);

    private sealed class DiscoveryTick
    {
        public static readonly DiscoveryTick Instance = new();
    }
}
