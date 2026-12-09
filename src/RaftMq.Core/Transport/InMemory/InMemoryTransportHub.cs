using System.Collections.Concurrent;

namespace RaftMq.Transport.InMemory;

/// <summary>
/// The in-process "broker" that <see cref="InMemoryTransport"/> instances exchange messages through.
/// Transports on the same hub reach each other; transports on different hubs never do.
/// </summary>
/// <remarks>
/// <para>
/// Use <see cref="Shared"/> for one hub per process, or create a hub per test so that tests running
/// in parallel cannot see each other's nodes.
/// </para>
/// <para>
/// Every node has a bounded inbox. A message for a full inbox, or one larger than
/// <see cref="MaxMessageSize"/>, is dropped and counted in <see cref="DroppedMessageCount"/>; the
/// sender never blocks and never sees an exception for it.
/// </para>
/// </remarks>
public sealed class InMemoryTransportHub
{
    /// <summary>
    /// The default for <see cref="MaxMessageSize"/>: 16 MiB, the RabbitMQ 4.x default.
    /// </summary>
    public const int DefaultMaxMessageSize = 16 * 1024 * 1024;

    /// <summary>
    /// The default for <see cref="InboxCapacity"/>: 4096 messages per node.
    /// </summary>
    public const int DefaultInboxCapacity = 4096;

    private readonly ConcurrentDictionary<InboxKey, InMemoryInbox> _inboxes = new();
    private long _droppedMessageCount;
    private long _failedCallbackCount;

    /// <summary>
    /// Creates a hub with <see cref="DefaultMaxMessageSize"/> and <see cref="DefaultInboxCapacity"/>.
    /// </summary>
    public InMemoryTransportHub()
        : this(DefaultMaxMessageSize, DefaultInboxCapacity)
    {
    }

    /// <summary>
    /// Creates a hub with the given limits.
    /// </summary>
    /// <param name="maxMessageSize">The largest payload, in bytes, that the hub delivers.</param>
    /// <param name="inboxCapacity">How many undelivered messages each node's inbox holds before dropping new ones.</param>
    /// <exception cref="ArgumentOutOfRangeException">A limit is less than 1.</exception>
    public InMemoryTransportHub(int maxMessageSize, int inboxCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inboxCapacity, 1);
        MaxMessageSize = maxMessageSize;
        InboxCapacity = inboxCapacity;
    }

    /// <summary>
    /// Gets the process-wide hub that <see cref="InMemoryTransport()"/> uses.
    /// </summary>
    public static InMemoryTransportHub Shared { get; } = new();

    /// <summary>
    /// Gets the largest payload, in bytes, that the hub delivers.
    /// </summary>
    public int MaxMessageSize { get; }

    /// <summary>
    /// Gets how many undelivered messages each node's inbox holds before new ones are dropped.
    /// </summary>
    public int InboxCapacity { get; }

    /// <summary>
    /// Gets how many messages the hub has dropped because an inbox was full or a payload was too large.
    /// </summary>
    public long DroppedMessageCount => Interlocked.Read(ref _droppedMessageCount);

    /// <summary>
    /// Gets how many times a <see cref="TransportContext.OnMessage"/> callback threw. The exception is
    /// swallowed so that delivery goes on; tests can assert that this stays at zero.
    /// </summary>
    public long FailedCallbackCount => Interlocked.Read(ref _failedCallbackCount);

    internal void Register(InboxKey key, InMemoryInbox inbox)
    {
        if (!_inboxes.TryAdd(key, inbox))
        {
            throw new InvalidOperationException(
                $"Node {key.Node} of cluster '{key.Cluster}' is already started on this hub.");
        }
    }

    internal void Unregister(InboxKey key, InMemoryInbox inbox) =>
        _inboxes.TryRemove(new KeyValuePair<InboxKey, InMemoryInbox>(key, inbox));

    internal void Send(InboxKey recipient, ReadOnlyMemory<byte> payload)
    {
        // A message for a node that is not live is lost, not dropped: only count drops of deliverable messages.
        if (_inboxes.TryGetValue(recipient, out var inbox) && Fits(payload))
        {
            inbox.Post(payload.ToArray());
        }
    }

    internal void Broadcast(string cluster, ReadOnlyMemory<byte> payload)
    {
        if (!Fits(payload))
        {
            return;
        }

        // One copy is shared by every recipient: InboundMessage payloads are read-only.
        ReadOnlyMemory<byte> copy = payload.ToArray();
        foreach (var (key, inbox) in _inboxes)
        {
            if (string.Equals(key.Cluster, cluster, StringComparison.Ordinal))
            {
                inbox.Post(copy);
            }
        }
    }

    internal void CountDrop() => Interlocked.Increment(ref _droppedMessageCount);

    internal void CountFailedCallback() => Interlocked.Increment(ref _failedCallbackCount);

    private bool Fits(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length <= MaxMessageSize)
        {
            return true;
        }

        CountDrop();
        return false;
    }
}
