using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace RaftMq.Engine;

/// <summary>
/// The <c>ExpectInitialMembers(n)</c> bootstrap handshake of one node, as a pure state machine:
/// it takes what the node hears on the control channel and the current time, and decides when to
/// lock a set, commit it, join an existing cluster or abandon the node's identity. It does no I/O
/// and is not thread-safe; the node loop owns it.
/// </summary>
/// <remarks>
/// <para>
/// Propose: while it has not locked, the node proposes the set it prefers (a set it belongs to that
/// a member it still hears has locked; the lowest such set by <see cref="NodeIdSetComparer"/>), or
/// else the <c>n</c> lowest ids among itself and the discovering nodes it heard within
/// <see cref="PeerExpiry"/>, or nothing until it has heard enough.
/// </para>
/// <para>
/// Lock: once the node belongs to its proposal and the latest message from every other member
/// proposes exactly that set, it decides to lock it (<see cref="LockSet"/>). It never locks another
/// set, even before the caller has stored the lock; the caller stores it and then reports
/// <see cref="LockPersisted"/>, and only then broadcasts it.
/// </para>
/// <para>
/// Commit: with its own lock stored, the node commits its set once every other member has locked
/// it too, or once it hears a leader whose incarnation is the set's hash (<see cref="CommitSet"/>).
/// Safety rests only on this: a node locks at most one set, and a set commits only when every
/// member locked it, so two committed sets never share a member.
/// </para>
/// <para>
/// Wait: a node never locks within <see cref="ListeningWindow"/> of its start, so that it hears
/// every live node once, and it does not lock while it hears members of an existing cluster of its
/// name (any role, as long as their heartbeat names a first configuration that hashes to their
/// incarnation), for at most <see cref="Timeout"/> after it first heard one (counted again after
/// a silence longer than <see cref="PeerExpiry"/>). Such a cluster may be
/// electing a leader; once the leader is heard, the node joins it. Without this wait, nodes that
/// start together while that cluster has no leader would form a rival cluster of the same name.
/// Waiting only delays a lock, so it does not touch the safety rule below.
/// </para>
/// <para>
/// Join: a node that has not locked and hears a leader of a cluster it does not belong to joins
/// it (<see cref="JoinCluster"/>). Abandon: a node that has locked but not committed within the
/// bootstrap timeout gives up its identity (<see cref="AbandonIdentity"/>); a node that has not
/// locked has promised nothing and waits as long as it takes.
/// </para>
/// </remarks>
internal sealed class BootstrapHandshake
{
    /// <summary>
    /// How many nodes the handshake tracks at most. A flood of invented ids on the control channel
    /// cannot grow it beyond this; the node heard longest ago is dropped first.
    /// </summary>
    internal const int MaxTrackedNodes = 1024;

    private readonly Dictionary<NodeId, Peer> _peers = [];
    private readonly Dictionary<NodeId, ImmutableSortedSet<NodeId>> _locks = [];
    private readonly DateTimeOffset _startedAt;
    private DateTimeOffset _lockedAt;
    private DateTimeOffset? _memberFirstHeard;
    private DateTimeOffset _memberLastHeard;
    private bool _done;

    /// <summary>
    /// Creates the handshake of a node that starts discovering.
    /// </summary>
    /// <param name="self">This node's id.</param>
    /// <param name="expected">How many nodes form the first configuration.</param>
    /// <param name="storedLock">The set this node locked before it restarted, or <see langword="null"/>.</param>
    /// <param name="peerExpiry">How long a node stays in the proposals after it was last heard.</param>
    /// <param name="listeningWindow">How long after its start the node listens before it may lock a set.</param>
    /// <param name="timeout">
    /// How long after locking the node may take to commit before it abandons its identity, and how
    /// long at most it waits for a leader of an existing cluster whose members it hears.
    /// </param>
    /// <param name="now">The current time.</param>
    public BootstrapHandshake(
        NodeId self,
        int expected,
        ImmutableSortedSet<NodeId>? storedLock,
        TimeSpan peerExpiry,
        TimeSpan listeningWindow,
        TimeSpan timeout,
        DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(expected, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(peerExpiry, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(listeningWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        Self = self;
        Expected = expected;
        PeerExpiry = peerExpiry;
        ListeningWindow = listeningWindow;
        Timeout = timeout;
        _startedAt = now;
        if (storedLock is not null)
        {
            Lock = storedLock;
            IsLockStored = true;
            _lockedAt = now;
            _locks[self] = storedLock;
        }

        Proposal = Lock ?? [];
    }

    /// <summary>
    /// Gets this node's id.
    /// </summary>
    public NodeId Self { get; }

    /// <summary>
    /// Gets how many nodes form the first configuration.
    /// </summary>
    public int Expected { get; }

    /// <summary>
    /// Gets how long a node stays in the proposals after it was last heard.
    /// </summary>
    public TimeSpan PeerExpiry { get; }

    /// <summary>
    /// Gets how long after its start the node listens before it may lock a set.
    /// </summary>
    public TimeSpan ListeningWindow { get; }

    /// <summary>
    /// Gets how long after locking the node may take to commit, and how long at most it waits for
    /// a leader of an existing cluster whose members it hears.
    /// </summary>
    public TimeSpan Timeout { get; }

    /// <summary>
    /// Gets the set the node proposes, empty while it has heard too few nodes.
    /// </summary>
    public ImmutableSortedSet<NodeId> Proposal { get; private set; }

    /// <summary>
    /// Gets the set the node decided to lock, stored or not, or <see langword="null"/>.
    /// </summary>
    public ImmutableSortedSet<NodeId>? Lock { get; private set; }

    /// <summary>
    /// Gets whether the lock is stored, so that the node may announce it.
    /// </summary>
    public bool IsLockStored { get; private set; }

    /// <summary>
    /// Gets whether the handshake ended: it decided to commit, join or abandon. It decides nothing more.
    /// </summary>
    public bool IsDone => _done;

    /// <summary>
    /// Gets when the node gives up its identity if it has not committed by then, or
    /// <see cref="DateTimeOffset.MaxValue"/> while it has not locked.
    /// </summary>
    public DateTimeOffset AbandonDeadline => Lock is null || _done ? DateTimeOffset.MaxValue : _lockedAt + Timeout;

    /// <summary>
    /// The incarnation of a cluster whose first configuration has <paramref name="voters"/>: a hash
    /// of them, so that every node given the same voters computes the same value.
    /// </summary>
    public static string IncarnationOf(IEnumerable<NodeId> voters)
    {
        ArgumentNullException.ThrowIfNull(voters);
        var text = string.Join(',', voters.Distinct().Order());
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Gets the set kept as <paramref name="node"/>'s proposal, empty if there is none. For tests.
    /// </summary>
    internal ImmutableSortedSet<NodeId> ProposedBy(NodeId node) =>
        _peers.TryGetValue(node, out var peer) ? peer.Proposed : [];

    /// <summary>
    /// Handles an <c>Announce</c> or <c>Heartbeat</c> from another node.
    /// </summary>
    /// <param name="from">The sender.</param>
    /// <param name="incarnation">The sender's incarnation, empty while it discovers.</param>
    /// <param name="isLeader">Whether the sender says it leads its incarnation (heartbeats only).</param>
    /// <param name="proposed">The sender's proposed set.</param>
    /// <param name="locked">The set the sender locked, or empty.</param>
    /// <param name="incarnationSet">The first configuration whose hash is the sender's incarnation, or empty.</param>
    /// <param name="now">The current time.</param>
    /// <returns>What the node does now.</returns>
    public BootstrapDecision Observe(
        NodeId from,
        string incarnation,
        bool isLeader,
        ImmutableSortedSet<NodeId> proposed,
        ImmutableSortedSet<NodeId> locked,
        ImmutableSortedSet<NodeId> incarnationSet,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(incarnation);
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentNullException.ThrowIfNull(locked);
        ArgumentNullException.ThrowIfNull(incarnationSet);
        if (_done || from == Self || from == default)
        {
            return BootstrapDecision.None;
        }

        // Only a set of the expected size can match this node's proposal, so no other is kept: its size
        // is up to the sender.
        Track(from, new Peer(now, incarnation.Length == 0, proposed.Count == Expected ? proposed : []));
        RecordLock(from, locked);

        var member = incarnation.Length > 0 && incarnationSet.Count > 0 && IncarnationOf(incarnationSet) == incarnation;
        if (member)
        {
            // A member of an existing cluster, of any role: wait for its leader rather than form a rival.
            // After a silence longer than the peer expiry, a new wait starts with its own timeout.
            if (_memberFirstHeard is null || now - _memberLastHeard > PeerExpiry)
            {
                _memberFirstHeard = now;
            }

            _memberLastHeard = now;
        }

        if (member && isLeader)
        {
            if (Lock is not null)
            {
                // A leader of the locked set's incarnation proves that every member locked it.
                if (IsLockStored && Lock.SetEquals(incarnationSet))
                {
                    return Finish(new CommitSet(Lock, incarnation));
                }
            }
            else if (!incarnationSet.Contains(Self))
            {
                return Finish(new JoinCluster(incarnationSet, incarnation));
            }
        }

        return Decide(now);
    }

    /// <summary>
    /// Handles a <c>BootstrapLock</c> from another node.
    /// </summary>
    public BootstrapDecision ObserveLock(NodeId from, ImmutableSortedSet<NodeId> set, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (_done || from == Self || from == default)
        {
            return BootstrapDecision.None;
        }

        if (_peers.TryGetValue(from, out var peer))
        {
            _peers[from] = peer with { LastSeen = now };
        }

        RecordLock(from, set);
        return Decide(now);
    }

    /// <summary>
    /// Reports that the lock decided by <see cref="LockSet"/> is stored.
    /// </summary>
    public BootstrapDecision LockPersisted(DateTimeOffset now)
    {
        if (Lock is null)
        {
            throw new InvalidOperationException("No lock was decided.");
        }

        IsLockStored = true;
        _locks[Self] = Lock;
        return _done ? BootstrapDecision.None : Decide(now);
    }

    /// <summary>
    /// Re-evaluates the proposal as nodes fall silent, and abandons the identity once the lock is
    /// older than the timeout.
    /// </summary>
    public BootstrapDecision Tick(DateTimeOffset now) => _done ? BootstrapDecision.None : Decide(now);

    private BootstrapDecision Decide(DateTimeOffset now)
    {
        if (Lock is { } locked)
        {
            if (IsLockStored && locked.All(m => _locks.TryGetValue(m, out var set) && set.SetEquals(locked)))
            {
                return Finish(new CommitSet(locked, IncarnationOf(locked)));
            }

            if (now >= _lockedAt + Timeout)
            {
                return Finish(BootstrapDecision.Abandon);
            }

            return BootstrapDecision.None;
        }

        Proposal = ChooseProposal(now);
        if (!IsWaiting(now) && Proposal.Count > 0 && Proposal.Contains(Self)
            && Proposal.All(m => m == Self || (Heard(m, now, out var peer) && peer.Proposed.SetEquals(Proposal))))
        {
            Lock = Proposal;
            _lockedAt = now;
            return new LockSet(Proposal);
        }

        return BootstrapDecision.None;
    }

    /// <summary>
    /// Whether the node may not lock yet: it is still listening after its start, or it hears
    /// members of an existing cluster and has not waited for their leader longer than the timeout.
    /// </summary>
    private bool IsWaiting(DateTimeOffset now) =>
        now - _startedAt < ListeningWindow
        || (_memberFirstHeard is { } first && now - _memberLastHeard <= PeerExpiry && now - first < Timeout);

    private ImmutableSortedSet<NodeId> ChooseProposal(DateTimeOffset now)
    {
        // Prefer a set this node belongs to that a member still heard has locked.
        ImmutableSortedSet<NodeId>? preferred = null;
        foreach (var (locker, set) in _locks)
        {
            if (locker != Self && Heard(locker, now, out _)
                && (preferred is null || NodeIdSetComparer.Instance.Compare(set, preferred) < 0))
            {
                preferred = set;
            }
        }

        if (preferred is not null)
        {
            return preferred;
        }

        var candidates = _peers
            .Where(p => p.Value.Discovering && now - p.Value.LastSeen <= PeerExpiry)
            .Select(p => p.Key)
            .Append(Self)
            .Order()
            .Take(Expected)
            .ToImmutableSortedSet();
        return candidates.Count < Expected ? [] : candidates;
    }

    private bool Heard(NodeId node, DateTimeOffset now, out Peer peer) =>
        _peers.TryGetValue(node, out peer!) && now - peer.LastSeen <= PeerExpiry;

    /// <summary>
    /// Records that <paramref name="from"/> locked <paramref name="set"/>, if it matters here: the
    /// set holds both this node and the sender. A node locks once, so its first lock is kept.
    /// </summary>
    private void RecordLock(NodeId from, ImmutableSortedSet<NodeId> set)
    {
        if (set.Count > 0 && set.Count == Expected && set.Contains(Self) && set.Contains(from)
            && !_locks.ContainsKey(from) && _locks.Count < MaxTrackedNodes)
        {
            _locks[from] = set;
        }
    }

    private void Track(NodeId node, Peer peer)
    {
        if (!_peers.ContainsKey(node) && _peers.Count >= MaxTrackedNodes)
        {
            var oldest = _peers.MinBy(p => p.Value.LastSeen).Key;
            _peers.Remove(oldest);
        }

        _peers[node] = peer;
    }

    private BootstrapDecision Finish(BootstrapDecision decision)
    {
        _done = true;
        return decision;
    }

    private readonly record struct Peer(DateTimeOffset LastSeen, bool Discovering, ImmutableSortedSet<NodeId> Proposed);
}

/// <summary>
/// What the <see cref="BootstrapHandshake"/> decided after an input.
/// </summary>
internal abstract record BootstrapDecision
{
    private protected BootstrapDecision()
    {
    }

    /// <summary>
    /// Gets the decision to do nothing yet.
    /// </summary>
    public static BootstrapDecision None { get; } = new NoDecision();

    /// <summary>
    /// Gets the decision to give up the node's identity: it locked a set that did not commit in time.
    /// </summary>
    public static BootstrapDecision Abandon { get; } = new AbandonIdentity();

    private sealed record NoDecision : BootstrapDecision;
}

/// <summary>
/// Lock <paramref name="Set"/>: store the lock, then report <see cref="BootstrapHandshake.LockPersisted"/> and broadcast it.
/// </summary>
internal sealed record LockSet(ImmutableSortedSet<NodeId> Set) : BootstrapDecision;

/// <summary>
/// Commit <paramref name="Set"/> as the first configuration, with <paramref name="Incarnation"/>.
/// </summary>
internal sealed record CommitSet(ImmutableSortedSet<NodeId> Set, string Incarnation) : BootstrapDecision;

/// <summary>
/// Join the existing cluster whose first configuration is <paramref name="Set"/>, with <paramref name="Incarnation"/>.
/// </summary>
internal sealed record JoinCluster(ImmutableSortedSet<NodeId> Set, string Incarnation) : BootstrapDecision;

/// <summary>
/// Give up the node's identity: wipe its storage and stop.
/// </summary>
internal sealed record AbandonIdentity : BootstrapDecision;
