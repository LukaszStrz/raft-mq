using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Storage;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// What one bootstrap simulation run does. Everything random in the run is drawn from <see cref="Seed"/>.
/// </summary>
internal sealed record BootstrapSimulationOptions(int Seed)
{
    /// <summary>
    /// Gets how long, in simulated time, faults, crashes and partitions are injected.
    /// </summary>
    public TimeSpan ChaosDuration { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long, in simulated time, the healed nodes may take until every one of them has
    /// committed or joined a configuration. Long enough for a few rounds of abandoned identities.
    /// </summary>
    public TimeSpan RecoveryLimit { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Gets the clock step.
    /// </summary>
    public TimeSpan Step { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Gets the discovery heartbeat interval, shorter than the default so that a run sees many rounds.
    /// </summary>
    public TimeSpan DiscoveryInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Gets how long a node may take from locking to committing, shorter than the default to match
    /// the shorter discovery interval.
    /// </summary>
    public TimeSpan BootstrapTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Gets how many crashes per second of simulated time the chaos phase injects, on average.
    /// </summary>
    public double CrashesPerSecond { get; init; } = 2;
}

/// <summary>
/// A deterministic simulation of the <c>ExpectInitialMembers(n)</c> bootstrap handshake: <c>n</c>,
/// <c>n + 1</c> or <c>2n</c> nodes (n from 1 to 5) start at about the same time over the
/// fault-injecting InMemory transport, on a <see cref="FakeTimeProvider"/>, with message loss,
/// delay, duplication and reordering, partitions, slow disks, and crashes and restarts during the
/// handshake. Each node runs the real <see cref="BootstrapHandshake"/> and stores its lock and its
/// configuration on an <see cref="InMemoryStorage"/> whose writes take time and are lost by a crash,
/// as <see cref="RaftNode"/> does; a node that abandons its identity wipes its disk and starts again
/// under a new id. The Raft part is left out: of the nodes that committed a set, the lowest one that
/// is up sends leader heartbeats for its incarnation, which a committed set's real leader would.
/// In the <c>burst</c> scenario, <c>n</c> new nodes start beside a cluster of <c>n</c> nodes that
/// already exists and has no leader for a while (its leader crashed and the rest elect another),
/// and their ids sort first.
/// </summary>
/// <remarks>
/// After every step it checks the safety properties: a node locks at most one set, ever; a node
/// commits a set only once every member has stored a lock on it; and no two committed sets share a
/// node; and a node does not lock a set within the listening window or while it hears members of
/// a committed cluster, unless it has heard them for longer than the bootstrap timeout. The run ends by healing everything and checking that every node commits or joins a
/// configuration within <see cref="BootstrapSimulationOptions.RecoveryLimit"/>.
/// </remarks>
internal sealed class BootstrapSimulation : IDisposable
{
    public const string LockedOnce = "A node locks at most one set";
    public const string CommitNeedsAllLocks = "A set commits only when every member locked it";
    public const string NoSharedMember = "No two committed sets share a node";
    public const string NoRival = "A node does not lock while it listens or hears an existing cluster";
    public const string Liveness = "Liveness";

    private const int TraceLength = 200;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Random _random;
    private readonly FakeTimeProvider _time = new(Start);
    private readonly Queue<string> _trace = new();
    private readonly List<BootstrapSimNode> _nodes = [];
    private readonly List<BootstrapSimNode> _gone = [];
    private readonly Dictionary<NodeId, ImmutableSortedSet<NodeId>> _locks = [];
    private readonly Dictionary<NodeId, ImmutableSortedSet<NodeId>> _committed = [];
    private readonly TimeSpan _maxDiskLatency;
    private readonly HashSet<string> _incarnations = [];
    private readonly string _existingIncarnation = string.Empty;
    private DateTimeOffset _leaderlessUntil;
    private DateTimeOffset? _healAt;
    private int _lastNodeId;
    private int _crashes;
    private int _partitions;
    private int _abandoned;
    private int _joined;

    public BootstrapSimulation(BootstrapSimulationOptions options)
    {
        Options = options;
        _random = new Random(Mix(options.Seed));
        Hub = new InMemoryTransportHub(InMemoryTransportHub.DefaultMaxMessageSize, InMemoryTransportHub.DefaultInboxCapacity, _time, new Random(_random.Next()));
        Expected = _random.Next(1, 6);
        Scenario = _random.Next(4) switch
        {
            0 => "n",
            1 => "n + 1",
            2 => "2n",
            _ => "burst",
        };
        var count = Scenario switch
        {
            "n" or "burst" => Expected,
            "n + 1" => Expected + 1,
            _ => 2 * Expected,
        };
        _maxDiskLatency = TimeSpan.FromMilliseconds(_random.Next(1, 21));
        for (var i = 0; i < count; i++)
        {
            // Concurrent starts, up to a few discovery rounds apart; now and then a node starts
            // late, possibly after the cluster formed.
            var delay = _random.NextDouble() < 0.2 ? _random.Next(1000, 6000) : _random.Next(0, 1000);
            _nodes.Add(new BootstrapSimNode(this, NewNodeId()) { RestartAt = Start + TimeSpan.FromMilliseconds(delay) });
        }

        if (Scenario == "burst")
        {
            // A cluster of n formed earlier, under ids that sort after the new nodes'. Its leader is
            // gone: the rest elect another one, which may take longer than the bootstrap timeout.
            var existing = Enumerable.Range(0, Expected).Select(_ => NewNodeId()).ToImmutableSortedSet();
            _existingIncarnation = BootstrapHandshake.IncarnationOf(existing);
            _incarnations.Add(_existingIncarnation);
            var configuration = new PersistedConfiguration(_existingIncarnation, new ClusterConfiguration(existing, [], []));
            foreach (var id in existing)
            {
                _locks[id] = existing;
                _committed[id] = existing;
                var node = new BootstrapSimNode(this, id) { RestartAt = Start };
                node.Preload(configuration);
                _nodes.Add(node);
            }

            _leaderlessUntil = Start + TimeSpan.FromMilliseconds(_random.Next(0, (int)(Options.BootstrapTimeout.TotalMilliseconds * 1.5)));
        }
    }

    public BootstrapSimulationOptions Options { get; }

    public InMemoryTransportHub Hub { get; }

    public int Expected { get; }

    public string Scenario { get; }

    public DateTimeOffset Now => _time.GetUtcNow();

    public IReadOnlyCollection<string> RecentEvents => _trace;

    /// <summary>
    /// Runs the simulation and returns a summary, or throws <see cref="SimulationFailure"/>.
    /// </summary>
    public string Run()
    {
        Trace($"{_nodes.Count} nodes ({Scenario}) expecting {Expected}, disk latency up to {_maxDiskLatency.TotalMilliseconds} ms");
        ChangeFaults();
        var chaosEnd = Now + Options.ChaosDuration;
        while (Now < chaosEnd)
        {
            StepAll();
            Chaos();
        }

        Recover();
        var incarnations = _committed.Values.Distinct(SetComparer.Instance).Count();
        return $"seed {Options.Seed}: {_nodes.Count} nodes ({Scenario}) expecting {Expected}, {_locks.Count} locks, {_committed.Count} commits in {incarnations} sets, "
            + $"{_joined} joins, {_abandoned} identities abandoned, {_crashes} crashes, {_partitions} partitions";
    }

    public NodeId NewNodeId() => NodeId.Parse((++_lastNodeId).ToString("x32", CultureInfo.InvariantCulture));

    public TimeSpan DrawDiskLatency() => TimeSpan.FromTicks((long)(_random.NextDouble() * _maxDiskLatency.Ticks));

    public TimeSpan DrawPhase() => TimeSpan.FromTicks((long)(_random.NextDouble() * Options.DiscoveryInterval.Ticks));

    /// <summary>
    /// Gets whether <paramref name="node"/> sends leader heartbeats: it is the lowest node that is
    /// up and committed the same set, as the set's elected leader would.
    /// </summary>
    public bool IsLeader(BootstrapSimNode node) =>
        node.Incarnation.Length > 0 && !node.Joined
        && (node.Incarnation != _existingIncarnation || Now >= _leaderlessUntil)
        && _nodes.Where(n => n.IsUp && !n.Joined && n.Incarnation == node.Incarnation).Min(n => n.Id) == node.Id;

    public void Trace(string message)
    {
        if (_trace.Count == TraceLength)
        {
            _trace.Dequeue();
        }

        _trace.Enqueue($"{(Now - Start).TotalMilliseconds,9:F0} ms  {message}");
    }

    /// <summary>
    /// Gets whether <paramref name="incarnation"/> is that of a committed set.
    /// </summary>
    public bool IsCommitted(string incarnation) => _incarnations.Contains(incarnation);

    /// <summary>
    /// A node decided to lock <paramref name="set"/>. It must have listened for the listening
    /// window since it started, and must not have heard a member of a committed cluster within the
    /// peer expiry, unless it first heard one at least the bootstrap timeout ago, counted from the
    /// end of the last silence longer than the peer expiry.
    /// </summary>
    public void OnLocking(NodeId node, ImmutableSortedSet<NodeId> set, DateTimeOffset startedAt, DateTimeOffset? memberFirstHeard, DateTimeOffset memberLastHeard)
    {
        if (Now - startedAt < ListeningWindow)
        {
            Fail(NoRival, $"{node} locked {Format(set)} {(Now - startedAt).TotalMilliseconds} ms after it started");
        }

        if (memberFirstHeard is { } first && Now - memberLastHeard <= PeerExpiry && Now - first < Options.BootstrapTimeout)
        {
            Fail(NoRival, $"{node} locked {Format(set)} {(Now - memberLastHeard).TotalMilliseconds} ms after it heard a member of a committed cluster");
        }
    }

    public TimeSpan PeerExpiry => Options.DiscoveryInterval * 5;

    public TimeSpan ListeningWindow => Options.DiscoveryInterval * 1.5;

    /// <summary>
    /// A node stored its lock on <paramref name="set"/>.
    /// </summary>
    public void OnLockStored(NodeId node, ImmutableSortedSet<NodeId> set)
    {
        if (_locks.TryGetValue(node, out var earlier) && !earlier.SetEquals(set))
        {
            Fail(LockedOnce, $"{node} locked {Format(earlier)} and then {Format(set)}");
        }

        _locks[node] = set;
        Trace($"{node} stored its lock on {Format(set)}");
    }

    /// <summary>
    /// A node decided to commit <paramref name="set"/>.
    /// </summary>
    public void OnCommitted(NodeId node, ImmutableSortedSet<NodeId> set)
    {
        foreach (var member in set)
        {
            if (!_locks.TryGetValue(member, out var locked) || !locked.SetEquals(set))
            {
                Fail(CommitNeedsAllLocks, $"{node} committed {Format(set)} but {member} has not stored a lock on it");
            }
        }

        _committed[node] = set;
        _incarnations.Add(BootstrapHandshake.IncarnationOf(set));
        foreach (var (other, otherSet) in _committed)
        {
            if (!otherSet.SetEquals(set) && otherSet.Overlaps(set))
            {
                Fail(NoSharedMember, $"{node} committed {Format(set)} and {other} committed {Format(otherSet)}");
            }
        }

        Trace($"{node} commits {Format(set)}");
    }

    public void OnJoined(NodeId node, ImmutableSortedSet<NodeId> set)
    {
        _joined++;
        Trace($"{node} joins the cluster of {Format(set)}");
    }

    public void OnAbandoned(NodeId old, NodeId replacement)
    {
        _abandoned++;
        Trace($"{old} abandons its identity and starts again as {replacement}");
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public void Fail(string invariant, string detail)
    {
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"{invariant} violated with seed {Options.Seed} at {(Now - Start).TotalMilliseconds:F0} ms: {detail}")
            .AppendLine(CultureInfo.InvariantCulture, $"Replay it with RAFTMQ_SEED={Options.Seed}. Last {_trace.Count} events:");
        foreach (var line in _trace)
        {
            text.AppendLine(line);
        }

        throw new SimulationFailure(invariant, Options.Seed, text.ToString());
    }

    public void Dispose()
    {
        foreach (var node in _nodes.Concat(_gone))
        {
            node.Dispose();
        }
    }

    public static string Format(IEnumerable<NodeId> set) => "{" + string.Join(',', set.Select(id => id.ToString().TrimStart('0'))) + "}";

    /// <summary>
    /// Spreads consecutive seeds over the generator's seed space: <see cref="Random"/> draws similar
    /// first values for close seeds, and the first draws pick the scenario.
    /// </summary>
    private static int Mix(int seed)
    {
        var z = (ulong)seed + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return (int)(z ^ (z >> 31));
    }

    private void StepAll()
    {
        _time.Advance(Options.Step);
        foreach (var node in _nodes.ToList())
        {
            if (!node.IsUp && node.RestartAt <= Now)
            {
                node.RestartAt = null;
                node.Start(Now);
            }

            WaitForDeliveries();
            node.Step(Now);
        }
    }

    private void Chaos()
    {
        var up = _nodes.Where(n => n.IsUp).ToList();
        if (up.Count > 0 && _random.NextDouble() < Options.CrashesPerSecond * Options.Step.TotalSeconds)
        {
            var node = up[_random.Next(up.Count)];
            var downtime = TimeSpan.FromMilliseconds(_random.Next(10, 2001));
            if (node.Incarnation == _existingIncarnation && IsLeader(node))
            {
                // The others elect a new leader, in one or two election timeouts.
                _leaderlessUntil = Now + TimeSpan.FromMilliseconds(_random.Next(300, 2001));
                Trace($"the leader of the existing cluster crashes; no leader until {(_leaderlessUntil - Start).TotalMilliseconds} ms");
            }

            node.Crash();
            _crashes++;
            if (_random.NextDouble() < 0.15 && node.Incarnation.Length == 0)
            {
                // The machine is gone for good: another one, with a new id and an empty disk, replaces
                // it. Only nodes still bootstrapping go: a cluster whose members are all gone leaves
                // nobody for new nodes to join, which no protocol fixes.
                var replacement = new BootstrapSimNode(this, NewNodeId()) { RestartAt = Now + downtime };
                _nodes.Remove(node);
                _gone.Add(node);
                _nodes.Add(replacement);
                Trace($"{node.Id} crashes for good; {replacement.Id} replaces it in {downtime.TotalMilliseconds} ms");
            }
            else
            {
                Trace($"{node.Id} crashes for {downtime.TotalMilliseconds} ms");
                node.RestartAt = Now + downtime;
            }
        }

        if (_healAt is null && _random.NextDouble() < 1.0 / 300)
        {
            var ids = _nodes.Where(n => n.IsUp).Select(n => n.Id).ToList();
            var side = ids.Where(_ => _random.NextDouble() < 0.5).ToList();
            if (side.Count > 0 && side.Count < ids.Count)
            {
                Hub.Partition(side, ids.Except(side));
                _healAt = Now + TimeSpan.FromMilliseconds(_random.Next(100, 3000));
                _partitions++;
                Trace($"partition {Format(side)} from the rest until {(_healAt.Value - Start).TotalMilliseconds} ms");
            }
        }
        else if (_healAt <= Now)
        {
            Hub.HealPartitions();
            _healAt = null;
            Trace("partition healed");
        }

        if (_random.NextDouble() < 1.0 / 500)
        {
            ChangeFaults();
        }
    }

    private void ChangeFaults()
    {
        var maxDelay = TimeSpan.FromMilliseconds(_random.Next(1, 31));
        Hub.Faults = new FaultPolicy
        {
            LossProbability = _random.NextDouble() * 0.3,
            DuplicateProbability = _random.NextDouble() * 0.1,
            ReorderProbability = _random.NextDouble() * 0.3,
            MinDelay = maxDelay / 4,
            MaxDelay = maxDelay,
        };
        Trace($"faults: {Hub.Faults}");
    }

    /// <summary>
    /// Heals the network, restarts every node and checks liveness: within
    /// <see cref="BootstrapSimulationOptions.RecoveryLimit"/> every node has committed or joined a
    /// configuration.
    /// </summary>
    private void Recover()
    {
        Trace("recovery: network healed, every node up");
        Hub.HealPartitions();
        _healAt = null;
        Hub.Faults = new FaultPolicy { MinDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(10) };
        foreach (var node in _nodes.Where(n => !n.IsUp))
        {
            node.RestartAt = Now;
        }

        var limit = Now + Options.RecoveryLimit;
        while (Now < limit)
        {
            StepAll();
            if (_nodes.All(n => n.IsUp && n.Incarnation.Length > 0))
            {
                return;
            }
        }

        var states = string.Join("; ", _nodes.Select(n => n.Describe()));
        Fail(Liveness, $"not every node committed or joined a configuration within {Options.RecoveryLimit.TotalSeconds} s. {states}");
    }

    private void WaitForDeliveries()
    {
        var spin = new SpinWait();
        var started = Environment.TickCount64;
        while (Hub.UndeliveredCount != 0)
        {
            if (Environment.TickCount64 - started > 10_000)
            {
                throw new TimeoutException("The transport did not deliver its messages within 10 s.");
            }

            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    private sealed class SetComparer : IEqualityComparer<ImmutableSortedSet<NodeId>>
    {
        public static readonly SetComparer Instance = new();

        public bool Equals(ImmutableSortedSet<NodeId>? x, ImmutableSortedSet<NodeId>? y) =>
            x is null ? y is null : y is not null && x.SetEquals(y);

        public int GetHashCode(ImmutableSortedSet<NodeId> obj) => BootstrapHandshake.IncarnationOf(obj).GetHashCode(StringComparison.Ordinal);
    }
}

/// <summary>
/// One node of the <see cref="BootstrapSimulation"/>: the real <see cref="BootstrapHandshake"/>,
/// stepped on the simulation's thread, with a disk whose writes take time and are lost if the node
/// crashes first. It follows <see cref="RaftNode"/>: it stores a lock before it broadcasts it, and
/// stores its configuration before it takes the incarnation.
/// </summary>
internal sealed class BootstrapSimNode : IDisposable
{
    private readonly BootstrapSimulation _simulation;
    private readonly ConcurrentQueue<Envelope> _inbox = new();
    private readonly Queue<(DateTimeOffset Due, ImmutableSortedSet<NodeId>? Lock, PersistedConfiguration? Configuration)> _writes = new();
    private InMemoryStorage _disk = new();
    private InMemoryTransport? _transport;
    private BootstrapHandshake? _handshake;
    private ImmutableSortedSet<NodeId> _lockedSet = [];
    private ImmutableSortedSet<NodeId> _incarnationSet = [];
    private DateTimeOffset _nextHeartbeat;
    private DateTimeOffset _lastWriteDue;
    private DateTimeOffset _startedAt;
    private DateTimeOffset? _memberFirstHeard;
    private DateTimeOffset _memberLastHeard;

    public BootstrapSimNode(BootstrapSimulation simulation, NodeId id)
    {
        _simulation = simulation;
        Id = id;
    }

    public NodeId Id { get; private set; }

    public bool IsUp => _transport is not null;

    public string Incarnation { get; private set; } = string.Empty;

    public bool Joined { get; private set; }

    public DateTimeOffset? RestartAt { get; set; }

    /// <summary>
    /// Stores <paramref name="configuration"/> before the first start: the node was a member of a
    /// cluster that formed before the run.
    /// </summary>
    public void Preload(PersistedConfiguration configuration) =>
        _disk.SaveConfigurationAsync(configuration).AsTask().GetAwaiter().GetResult();

    public void Start(DateTimeOffset now)
    {
        var state = _disk.LoadAsync().AsTask().GetAwaiter().GetResult();
        _lockedSet = state.BootstrapLock ?? [];
        if (state.Configuration is { } stored)
        {
            Incarnation = stored.Incarnation;
            _incarnationSet = stored.Configuration.Voters;
            Joined = !_incarnationSet.Contains(Id);
            _handshake = null;
        }
        else
        {
            Incarnation = string.Empty;
            _incarnationSet = [];
            Joined = false;
            var options = _simulation.Options;
            _handshake = new BootstrapHandshake(Id, _simulation.Expected, state.BootstrapLock, _simulation.PeerExpiry, _simulation.ListeningWindow, options.BootstrapTimeout, now);
            _startedAt = now;
            _memberFirstHeard = null;
        }

        _simulation.Trace($"{Id} starts{(state.BootstrapLock is { } locked ? $" locked on {BootstrapSimulation.Format(locked)}" : string.Empty)}{(Incarnation.Length > 0 ? " with its configuration" : string.Empty)}");
        _nextHeartbeat = now + _simulation.DrawPhase();
        _transport = new InMemoryTransport(_simulation.Hub);
        _transport.StartAsync(new TransportContext(Simulation.ClusterName, Id, OnMessage), CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Crash()
    {
        _transport!.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _transport = null;
        _handshake = null;
        _inbox.Clear();
        _writes.Clear();
        _lastWriteDue = default;
    }

    public void Dispose()
    {
        if (IsUp)
        {
            Crash();
        }

        _disk.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public string Describe() =>
        $"{Id}: {(IsUp ? "up" : "down")}, proposes {BootstrapSimulation.Format(_handshake?.Proposal ?? [])}, locked {BootstrapSimulation.Format(_lockedSet)}, "
        + (Incarnation.Length > 0 ? $"{(Joined ? "joined" : "committed")} {BootstrapSimulation.Format(_incarnationSet)}" : "discovering");

    public void Step(DateTimeOffset now)
    {
        if (!IsUp)
        {
            return;
        }

        while (_inbox.TryDequeue(out var envelope))
        {
            if (_handshake is not { } handshake)
            {
                continue;
            }

            if (envelope.Body is Heartbeat && _simulation.IsCommitted(envelope.Incarnation))
            {
                if (_memberFirstHeard is null || now - _memberLastHeard > _simulation.PeerExpiry)
                {
                    _memberFirstHeard = now;
                }

                _memberLastHeard = now;
            }

            Act(envelope.Body switch
            {
                Announce announce => handshake.Observe(envelope.From, envelope.Incarnation, false, announce.ProposedSet, [], [], now),
                Heartbeat heartbeat => handshake.Observe(envelope.From, envelope.Incarnation, heartbeat.IsLeader, heartbeat.ProposedSet, heartbeat.LockedSet, heartbeat.IncarnationSet, now),
                BootstrapLock locked => handshake.ObserveLock(envelope.From, locked.Set, now),
                _ => BootstrapDecision.None,
            }, now);
            if (!IsUp)
            {
                return;
            }
        }

        while (_writes.TryPeek(out var write) && write.Due <= now)
        {
            _writes.Dequeue();
            Complete(write.Lock, write.Configuration, now);
        }

        if (now >= _nextHeartbeat)
        {
            _nextHeartbeat = now + _simulation.Options.DiscoveryInterval;
            if (_handshake is { } handshake)
            {
                Act(handshake.Tick(now), now);
                if (!IsUp)
                {
                    return;
                }
            }

            var isLeader = _simulation.IsLeader(this);
            Broadcast(new Heartbeat(isLeader, _handshake?.Proposal ?? [], _lockedSet, _incarnationSet));
        }
    }

    private void Act(BootstrapDecision decision, DateTimeOffset now)
    {
        switch (decision)
        {
            case LockSet locking:
                _simulation.OnLocking(Id, locking.Set, _startedAt, _memberFirstHeard, _memberLastHeard);
                Write(locking.Set, null, now);
                break;
            case CommitSet commit:
                _simulation.OnCommitted(Id, commit.Set);
                Write(null, new PersistedConfiguration(commit.Incarnation, new ClusterConfiguration(commit.Set, [], [])), now);
                break;
            case JoinCluster join:
                Write(null, new PersistedConfiguration(join.Incarnation, new ClusterConfiguration(join.Set, [], [])), now);
                break;
            case AbandonIdentity:
                Abandon(now);
                break;
        }
    }

    private void Write(ImmutableSortedSet<NodeId>? locked, PersistedConfiguration? configuration, DateTimeOffset now)
    {
        var due = now + _simulation.DrawDiskLatency();
        _lastWriteDue = due > _lastWriteDue ? due : _lastWriteDue;
        _writes.Enqueue((_lastWriteDue, locked, configuration));
    }

    private void Complete(ImmutableSortedSet<NodeId>? locked, PersistedConfiguration? configuration, DateTimeOffset now)
    {
        if (locked is not null)
        {
            _disk.SaveBootstrapLockAsync(locked).AsTask().GetAwaiter().GetResult();
            _simulation.OnLockStored(Id, locked);
            _lockedSet = locked;
            var decision = _handshake!.LockPersisted(now);
            Broadcast(new BootstrapLock(locked));
            Act(decision, now);
        }

        if (configuration is not null)
        {
            _disk.SaveConfigurationAsync(configuration).AsTask().GetAwaiter().GetResult();
            Incarnation = configuration.Incarnation;
            _incarnationSet = configuration.Configuration.Voters;
            Joined = !_incarnationSet.Contains(Id);
            _handshake = null;
            if (Joined)
            {
                _simulation.OnJoined(Id, _incarnationSet);
            }
        }
    }

    /// <summary>
    /// Gives up the identity, as <see cref="RaftNode"/> does: wipes the disk and stops; the host
    /// then starts a new node under a new id.
    /// </summary>
    private void Abandon(DateTimeOffset now)
    {
        var old = Id;
        Crash();
        _disk.WipeAsync().AsTask().GetAwaiter().GetResult();
        Id = _simulation.NewNodeId();
        _simulation.OnAbandoned(old, Id);
        Start(now);
    }

    private void Broadcast(MessageBody body)
    {
        var envelope = new Envelope(ProtocolVersion.Current, Simulation.ClusterName, Id, null, 0, Incarnation, body);
        _transport!.BroadcastAsync(JsonMessageSerializer.Default.Serialize(envelope), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    private ValueTask OnMessage(InboundMessage message)
    {
        var envelope = JsonMessageSerializer.Default.Deserialize(message.Payload);
        if (envelope.From != Id && envelope.IsBroadcast && envelope.Body is Announce or Heartbeat or BootstrapLock)
        {
            _inbox.Enqueue(envelope);
        }

        return default;
    }
}
