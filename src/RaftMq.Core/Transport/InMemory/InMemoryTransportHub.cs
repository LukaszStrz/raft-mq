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
/// <para>
/// The hub can also inject network faults for tests: random loss, delay, duplication and
/// reordering through <see cref="Faults"/>, partitions through <see cref="Partition"/> and
/// <see cref="BlockLink"/>, and paused nodes through <see cref="PauseNode"/>. Random draws come from
/// the <see cref="Random"/> passed to the constructor and delays run on its
/// <see cref="TimeProvider"/>, so a seeded <see cref="Random"/> and a fake clock make a run
/// reproducible. Partitions and pauses address nodes by id in every cluster on the hub.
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

    // Guards everything below it: the fault decisions, the delivery schedule and the partitions.
    private readonly Lock _faultGate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Random _random;
    private readonly HashSet<(NodeId From, NodeId To)> _blockedLinks = [];
    private readonly HashSet<NodeId> _pausedNodes = [];
    private readonly PriorityQueue<ScheduledMessage, (TimeSpan Due, long Sequence)> _scheduled = new();
    private readonly Dictionary<(NodeId From, InboxKey To), TimeSpan> _linkTails = [];
    private FaultPolicy _faults = FaultPolicy.None;
    private readonly long _origin;
    private ITimer? _timer;
    private TimeSpan _armedFor = TimeSpan.MaxValue;
    private long _sequence;

    private long _droppedMessageCount;
    private long _failedCallbackCount;
    private long _lostMessageCount;
    private long _undeliveredCount;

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
        : this(maxMessageSize, inboxCapacity, TimeProvider.System, new Random())
    {
    }

    /// <summary>
    /// Creates a hub with the default limits that draws faults from <paramref name="random"/> and
    /// times delays with <paramref name="timeProvider"/>.
    /// </summary>
    /// <param name="timeProvider">The clock that delayed messages wait on.</param>
    /// <param name="random">The source of every fault decision; seed it to make a run reproducible.</param>
    public InMemoryTransportHub(TimeProvider timeProvider, Random random)
        : this(DefaultMaxMessageSize, DefaultInboxCapacity, timeProvider, random)
    {
    }

    /// <summary>
    /// Creates a hub with the given limits that draws faults from <paramref name="random"/> and
    /// times delays with <paramref name="timeProvider"/>.
    /// </summary>
    /// <param name="maxMessageSize">The largest payload, in bytes, that the hub delivers.</param>
    /// <param name="inboxCapacity">How many undelivered messages each node's inbox holds before dropping new ones.</param>
    /// <param name="timeProvider">The clock that delayed messages wait on.</param>
    /// <param name="random">
    /// The source of every fault decision; seed it to make a run reproducible. The hub uses it only
    /// under its own lock, so it must not be shared with code running at the same time.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A limit is less than 1.</exception>
    public InMemoryTransportHub(int maxMessageSize, int inboxCapacity, TimeProvider timeProvider, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inboxCapacity, 1);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(random);
        MaxMessageSize = maxMessageSize;
        InboxCapacity = inboxCapacity;
        _timeProvider = timeProvider;
        _random = random;
        _origin = timeProvider.GetTimestamp();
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

    /// <summary>
    /// Gets how many messages injected faults have lost: random loss, and messages sent or still in
    /// flight across a blocked link. A broadcast counts once for each recipient it did not reach.
    /// </summary>
    public long LostMessageCount => Interlocked.Read(ref _lostMessageCount);

    /// <summary>
    /// Gets or sets the random faults injected into messages sent from now on. Messages already in
    /// flight keep the delay they were given. The default is <see cref="FaultPolicy.None"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The policy's <see cref="FaultPolicy.MaxDelay"/> is less than its <see cref="FaultPolicy.MinDelay"/>.</exception>
    public FaultPolicy Faults
    {
        get
        {
            lock (_faultGate)
            {
                return _faults;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate();
            lock (_faultGate)
            {
                _faults = value;
            }
        }
    }

    /// <summary>
    /// Cuts every link between the two groups of nodes, in both directions. Messages sent across the
    /// cut, and those already in flight across it, are lost until the links are healed. Links inside
    /// each group are not changed, and a node is never cut off from itself.
    /// </summary>
    /// <param name="side">The nodes on one side of the partition.</param>
    /// <param name="otherSide">The nodes on the other side.</param>
    public void Partition(IEnumerable<NodeId> side, IEnumerable<NodeId> otherSide)
    {
        ArgumentNullException.ThrowIfNull(side);
        ArgumentNullException.ThrowIfNull(otherSide);
        var left = side.ToArray();
        var right = otherSide.ToArray();
        lock (_faultGate)
        {
            foreach (var a in left)
            {
                foreach (var b in right)
                {
                    if (a != b)
                    {
                        _blockedLinks.Add((a, b));
                        _blockedLinks.Add((b, a));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Cuts the link from one node to another in one direction only: <paramref name="to"/> stops
    /// hearing from <paramref name="from"/>, but still reaches it.
    /// </summary>
    /// <param name="from">The sender whose messages are lost.</param>
    /// <param name="to">The recipient that no longer receives them.</param>
    public void BlockLink(NodeId from, NodeId to)
    {
        if (from == to)
        {
            return;
        }

        lock (_faultGate)
        {
            _blockedLinks.Add((from, to));
        }
    }

    /// <summary>
    /// Restores the link from one node to another, in that direction only.
    /// </summary>
    /// <param name="from">The sender.</param>
    /// <param name="to">The recipient.</param>
    public void UnblockLink(NodeId from, NodeId to)
    {
        lock (_faultGate)
        {
            _blockedLinks.Remove((from, to));
        }
    }

    /// <summary>
    /// Restores every link cut by <see cref="Partition"/> or <see cref="BlockLink"/>. Messages lost
    /// while the links were cut stay lost.
    /// </summary>
    public void HealPartitions()
    {
        lock (_faultGate)
        {
            _blockedLinks.Clear();
        }
    }

    /// <summary>
    /// Stops delivering messages to a node, as if its process were frozen or its consumer stopped.
    /// A callback in progress finishes; later messages queue in the node's bounded inbox (and are
    /// dropped once it is full) until <see cref="ResumeNode"/>. The pause also applies to a
    /// transport started later with the same id. Sending from the node is not affected.
    /// </summary>
    /// <param name="node">The node to pause.</param>
    public void PauseNode(NodeId node)
    {
        lock (_faultGate)
        {
            _pausedNodes.Add(node);
            foreach (var (key, inbox) in _inboxes)
            {
                if (key.Node == node)
                {
                    inbox.Pause();
                }
            }
        }
    }

    /// <summary>
    /// Resumes delivery to a paused node, starting with the messages that queued while it was paused.
    /// </summary>
    /// <param name="node">The node to resume.</param>
    public void ResumeNode(NodeId node)
    {
        lock (_faultGate)
        {
            _pausedNodes.Remove(node);
            foreach (var (key, inbox) in _inboxes)
            {
                if (key.Node == node)
                {
                    inbox.Resume();
                }
            }
        }
    }

    internal void Register(InboxKey key, InMemoryInbox inbox)
    {
        lock (_faultGate)
        {
            if (!_inboxes.TryAdd(key, inbox))
            {
                throw new InvalidOperationException(
                    $"Node {key.Node} of cluster '{key.Cluster}' is already started on this hub.");
            }

            if (_pausedNodes.Contains(key.Node))
            {
                inbox.Pause();
            }
        }
    }

    internal void Unregister(InboxKey key, InMemoryInbox inbox) =>
        _inboxes.TryRemove(new KeyValuePair<InboxKey, InMemoryInbox>(key, inbox));

    internal void Send(NodeId from, InboxKey recipient, ReadOnlyMemory<byte> payload)
    {
        // A message for a node that is not live is lost, not dropped: only count drops of deliverable messages.
        if (_inboxes.ContainsKey(recipient) && Fits(payload))
        {
            lock (_faultGate)
            {
                Route(from, recipient, payload.ToArray());
            }
        }
    }

    internal void Broadcast(InboxKey sender, ReadOnlyMemory<byte> payload)
    {
        if (!Fits(payload))
        {
            return;
        }

        // One copy is shared by every recipient: InboundMessage payloads are read-only.
        ReadOnlyMemory<byte> copy = payload.ToArray();
        var recipients = new List<InboxKey>();
        foreach (var key in _inboxes.Keys)
        {
            if (string.Equals(key.Cluster, sender.Cluster, StringComparison.Ordinal))
            {
                recipients.Add(key);
            }
        }

        // Fault draws must follow a fixed recipient order, or the same seed would give other results.
        recipients.Sort(static (a, b) => a.Node.CompareTo(b.Node));
        lock (_faultGate)
        {
            foreach (var recipient in recipients)
            {
                Route(sender.Node, recipient, copy);
            }
        }
    }

    /// <summary>
    /// Gets how many messages sit in inboxes, or in a callback that has not returned yet. A paused
    /// node's messages count until it resumes. A deterministic simulation that delivers messages
    /// only by advancing a fake clock waits for zero before it reads what its nodes received.
    /// </summary>
    internal long UndeliveredCount => Interlocked.Read(ref _undeliveredCount);

    internal void CountUndelivered(int delta) => Interlocked.Add(ref _undeliveredCount, delta);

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

    // Called under _faultGate. Draws happen only for faults that are switched on, so a fault-free
    // hub never touches the Random and adding a fault does not shift the draws of the others.
    private void Route(NodeId from, InboxKey to, ReadOnlyMemory<byte> payload)
    {
        if (_blockedLinks.Contains((from, to.Node)))
        {
            Interlocked.Increment(ref _lostMessageCount);
            return;
        }

        var policy = _faults;
        if (policy.IsFaultFree && _scheduled.Count == 0)
        {
            Deliver(to, payload);
            return;
        }

        if (policy.LossProbability > 0 && _random.NextDouble() < policy.LossProbability)
        {
            Interlocked.Increment(ref _lostMessageCount);
            return;
        }

        var now = Now();
        Schedule(from, to, payload, policy, now);
        if (policy.DuplicateProbability > 0 && _random.NextDouble() < policy.DuplicateProbability)
        {
            Schedule(from, to, payload, policy, now);
        }

        DeliverDue(now);
    }

    private void Schedule(NodeId from, InboxKey to, ReadOnlyMemory<byte> payload, FaultPolicy policy, TimeSpan now)
    {
        var delay = policy.MinDelay;
        var spread = policy.MaxDelay - policy.MinDelay;
        if (spread > TimeSpan.Zero)
        {
            delay += TimeSpan.FromTicks((long)(_random.NextDouble() * spread.Ticks));
        }

        var due = now + delay;
        var reorder = policy.ReorderProbability > 0
            && policy.MaxDelay > TimeSpan.Zero
            && _random.NextDouble() < policy.ReorderProbability;
        if (!reorder)
        {
            // Keep the link in order: never due before an earlier in-order message on the same link.
            var link = (from, to);
            if (_linkTails.TryGetValue(link, out var tail) && tail > due)
            {
                due = tail;
            }

            _linkTails[link] = due;
        }

        _scheduled.Enqueue(new ScheduledMessage(from, to, payload), (due, _sequence++));
    }

    // Called under _faultGate: hands every message that is due to its inbox, in (due, send) order,
    // and arms the timer for the next one.
    private void DeliverDue(TimeSpan now)
    {
        while (_scheduled.TryPeek(out var message, out var priority))
        {
            if (priority.Due > now)
            {
                if (priority.Due < _armedFor)
                {
                    _timer ??= _timeProvider.CreateTimer(
                        static state => ((InMemoryTransportHub)state!).OnTimer(),
                        this,
                        Timeout.InfiniteTimeSpan,
                        Timeout.InfiniteTimeSpan);
                    _armedFor = priority.Due;
                    _timer.Change(priority.Due - now, Timeout.InfiniteTimeSpan);
                }

                return;
            }

            _scheduled.Dequeue();

            // Once the last in-order message of a link is due, later ones are due no earlier anyway.
            var link = (message.From, message.To);
            if (_linkTails.TryGetValue(link, out var tail) && tail <= priority.Due)
            {
                _linkTails.Remove(link);
            }

            if (_blockedLinks.Contains((message.From, message.To.Node)))
            {
                Interlocked.Increment(ref _lostMessageCount);
            }
            else
            {
                Deliver(message.To, message.Payload);
            }
        }

        // Nothing left to wait for: release the timer, so an idle hub holds no timer at all.
        _linkTails.Clear();
        _timer?.Dispose();
        _timer = null;
        _armedFor = TimeSpan.MaxValue;
    }

    private void OnTimer()
    {
        lock (_faultGate)
        {
            _armedFor = TimeSpan.MaxValue;
            DeliverDue(Now());
        }
    }

    // Monotonic time since the hub was created, so a wall-clock change never reorders or stalls the schedule.
    private TimeSpan Now() => _timeProvider.GetElapsedTime(_origin);

    private void Deliver(InboxKey to, ReadOnlyMemory<byte> payload)
    {
        if (_inboxes.TryGetValue(to, out var inbox))
        {
            inbox.Post(payload);
        }
    }

    private readonly record struct ScheduledMessage(NodeId From, InboxKey To, ReadOnlyMemory<byte> Payload);
}
