using System.Globalization;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Engine;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// A deterministic simulation of a Raft cluster: 3 to 7 voters and 1 or 2 spare nodes over the
/// fault-injecting InMemory transport, on a <see cref="FakeTimeProvider"/>, with random proposals,
/// message loss, delay, duplication and reordering, partitions, slow disks, crashes, restarts and
/// read barriers on random nodes, with snapshots, log compaction and snapshot transfers. Leaders
/// add the nodes they hear on their own (automatic membership), and also add nodes that are not members (as learners, promoted once caught up) and remove members, the
/// leader itself included, one change at a time; a removed node, often down when its removal
/// commits, learns of it when it comes back, wipes its disk and starts again under a new id. Nodes also leave gracefully, leaders included, which hand leadership over first, and come back under a new id once removed. Simulated clients retry proposals with the same id, possibly through another
/// leader, as a duplicated or reordered forward or a caller's retry would, give up on some, and
/// come and go so their sessions expire. The
/// <see cref="InvariantChecker"/> checks the Raft safety properties after every step, and the run
/// ends by healing everything and checking that the cluster commits again.
/// </summary>
/// <remarks>
/// One thread steps every node, in node order, and every random choice comes from the seed, so a
/// seed replays the same run. The transport delivers on its own threads, so the simulation waits
/// until every delivered message has reached its node's inbox before it steps the node.
/// </remarks>
internal sealed class Simulation : IDisposable
{
    public const string ClusterName = "simulation";

    private const int TraceLength = 200;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Random _random;
    private readonly FakeTimeProvider _time = new(Start);
    private readonly Queue<string> _trace = new();
    private readonly TimeSpan _maxDiskLatency;
    private DateTimeOffset? _healAt;
    private DateTimeOffset _nextOutage;
    private readonly List<NodeId> _cutOff = [];
    private int _crashes;
    private int _partitions;
    private int _transfers;
    private int _proposals;
    private int _reads;
    private int _retries;
    private int _membershipChanges;
    private int _leaves;
    private int _lastNodeId;
    private readonly List<SimClient> _clients = [];
    private readonly Dictionary<Guid, SimClient> _allClients = [];
    private readonly Dictionary<string, InvariantChecker> _checkers = [];
    private string? _quietIncarnation;
    private bool _chaos;

    public Simulation(SimulationOptions options)
    {
        Options = options;
        _random = new Random(options.Seed);
        Hub = new InMemoryTransportHub(InMemoryTransportHub.DefaultMaxMessageSize, InMemoryTransportHub.DefaultInboxCapacity, _time, new Random(_random.Next()));
        var count = options.NodeCount ?? _random.Next(3, 8);
        var spares = options.SpareNodes ?? _random.Next(1, 3);
        if (options.SplitBootstrap)
        {
            // A second cluster of the same name formed on 3 to 5 other nodes; which of the two sets
            // sorts first, and so stays, depends on which got the lower ids. Like a crash, a member
            // giving up its identity on its own leaves a cluster short of a voter, which only
            // clusters of at least MinVoters (3) survive.
            var second = _random.Next(3, 6);
            var secondFirst = _random.NextDouble() < 0.5;
            var secondIds = secondFirst ? Enumerable.Range(0, second).Select(_ => NewNodeId()).ToList() : [];
            var firstIds = Enumerable.Range(0, count + spares).Select(_ => NewNodeId()).ToList();
            secondIds = secondFirst ? secondIds : [.. Enumerable.Range(0, second).Select(_ => NewNodeId())];
            Configuration = new ClusterConfiguration(firstIds.Take(count), [], []);
            SecondConfiguration = new ClusterConfiguration(secondIds, [], []);
            Nodes = [.. firstIds.Select(id => new SimNode(this, id, Configuration)), .. secondIds.Select(id => new SimNode(this, id, SecondConfiguration))];
        }
        else
        {
            var ids = Enumerable.Range(1, count + spares).Select(_ => NewNodeId()).ToList();
            Configuration = new ClusterConfiguration(ids.Take(count), [], []);
            Nodes = [.. ids.Select(id => new SimNode(this, id, Configuration))];
        }

        _maxDiskLatency = TimeSpan.FromMilliseconds(_random.Next(1, 21));
        Checker = CheckerFor(RaftNode.IncarnationOf(Configuration));
        for (var i = 0; i < 3; i++)
        {
            AddClient();
        }
    }

    public SimulationOptions Options { get; }

    public InMemoryTransportHub Hub { get; }

    public IReadOnlyList<SimNode> Nodes { get; }

    /// <summary>
    /// Gets the initial configuration, which every node starts with: the spare nodes are not members.
    /// </summary>
    public ClusterConfiguration Configuration { get; }

    /// <summary>
    /// Gets the initial configuration of the second cluster of a split bootstrap, or <see langword="null"/>.
    /// </summary>
    public ClusterConfiguration? SecondConfiguration { get; }

    /// <summary>
    /// Gets the checker of the cluster of <see cref="Configuration"/>.
    /// </summary>
    public InvariantChecker Checker { get; }

    /// <summary>
    /// Gets the checker of a cluster incarnation: each cluster of a split bootstrap has its own log.
    /// </summary>
    public InvariantChecker CheckerFor(string incarnation)
    {
        if (!_checkers.TryGetValue(incarnation, out var checker))
        {
            checker = new InvariantChecker(this);
            _checkers.Add(incarnation, checker);
        }

        return checker;
    }

    /// <summary>
    /// Gets the initial configuration whose voters name <paramref name="incarnation"/>.
    /// </summary>
    public ClusterConfiguration ConfigurationOf(string incarnation) =>
        new[] { Configuration, SecondConfiguration }.Single(c => c is not null && RaftNode.IncarnationOf(c) == incarnation)!;

    /// <summary>
    /// Gets how many nodes left the cluster gracefully, and how many of them led when they started.
    /// </summary>
    public int LeavesDone { get; private set; }

    public int LeaderLeavesDone { get; private set; }

    /// <summary>
    /// Gets how many leaders that left handed leadership to another node before they were removed.
    /// </summary>
    public int LeaderHandovers { get; private set; }

    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>
    /// Gets the last events of the run, oldest first.
    /// </summary>
    public IReadOnlyCollection<string> RecentEvents => _trace;

    /// <summary>
    /// Runs the simulation and returns a summary, or throws <see cref="SimulationFailure"/>.
    /// </summary>
    public string Run()
    {
        Trace($"{Configuration.Voters.Count} voters and {Nodes.Count - Configuration.Voters.Count} spare nodes, disk latency up to {_maxDiskLatency.TotalMilliseconds} ms, broken rule {Options.BrokenRule}");
        foreach (var node in Nodes)
        {
            node.Start(Now, NewRandom());
        }

        ChangeFaults();
        if (SecondConfiguration is { } second)
        {
            StartSplit(second);
        }

        _chaos = true;
        var chaosEnd = Now + (Options.SlowOutage ? Options.OutageInterval * (Nodes.Count + 1) : Options.ChaosDuration);
        _nextOutage = Now + Options.OutageInterval;
        while (Now < chaosEnd)
        {
            StepAll();
            Chaos();
        }

        _chaos = false;
        Recover();
        var split = SecondConfiguration is null
            ? string.Empty
            : $"split bootstrap with {SecondConfiguration.Voters.Count} voters{(_quietIncarnation is null ? string.Empty : ", the later set quiet")}: "
                + $"{_checkers.Values.Sum(c => c.Dissolved)} members dissolved, {_checkers.Values.Sum(c => c.SplitsRecorded)} recorded the split, {_checkers.Values.Sum(c => c.Orphans)} gave up alone; ";
        return $"seed {Options.Seed}: {split}{Configuration.Voters.Count} voters and {Nodes.Count - Configuration.Voters.Count} spares, {_membershipChanges} membership changes, {LeavesDone} of {_leaves} leaves done ({LeaderLeavesDone} by leaders, {LeaderHandovers} handed over), {Checker.Wipes} removed nodes wiped, {Checker.LeadersElected} terms with a leader, "
            + $"{Checker.CommittedCount} entries committed of {_proposals} proposed ({_retries} retries, {Checker.Duplicates} skipped, "
            + $"{Checker.Expirations} sessions expired), "
            + $"{Checker.ReadsDone} reads passed and {Checker.ReadsFailed} failed of {_reads}, {_crashes} crashes, {_partitions} partitions, {_transfers} leadership transfers, "
            + $"{Checker.SnapshotsTaken} snapshots taken, {Checker.SnapshotsInstalled} installed from {Checker.ChunksSent} chunks";
    }

    /// <summary>
    /// Gets an id no node had before: ids come from a counter, so that a seed replays the same run.
    /// </summary>
    public NodeId NewNodeId() => NodeId.Parse((++_lastNodeId).ToString("x32", CultureInfo.InvariantCulture));

    /// <summary>
    /// Gets a source of election timeout jitter for a node that starts.
    /// </summary>
    public Random NewRandom() => new(_random.Next());

    public TimeSpan DrawDiskLatency() => TimeSpan.FromTicks((long)(_random.NextDouble() * _maxDiskLatency.Ticks));

    public void Trace(string message)
    {
        if (_trace.Count == TraceLength)
        {
            _trace.Dequeue();
        }

        _trace.Enqueue($"{(Now - Start).TotalMilliseconds,9:F0} ms  {message}");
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

    /// <summary>
    /// A node applied a proposal, or skipped a duplicate of one with its cached result: its client
    /// gets the result.
    /// </summary>
    public void OnResult(ProposalId id) => _allClients[id.ClientId].Received(id.Sequence);

    /// <summary>
    /// Gets whether the client of <paramref name="id"/> got its result or gave up on it.
    /// </summary>
    public bool IsSettled(ProposalId id) => _allClients[id.ClientId].IsSettled(id.Sequence);

    /// <summary>
    /// A member applied a Dissolve that recorded the split. Now and then, while the chaos runs, it is
    /// cut off from its own cluster for two <see cref="RaftTimingOptions.StaleNodeTimeout"/>s
    /// while it still hears the other one: it must keep its identity.
    /// </summary>
    public void OnSplitRecorded(SimNode node)
    {
        if (!_chaos || _healAt is not null || _random.NextDouble() >= 0.5)
        {
            return;
        }

        var peers = Nodes.Where(n => n != node && n.Incarnation == node.Incarnation).Select(n => n.Id).ToList();
        if (peers.Count == 0)
        {
            return;
        }

        Hub.Partition([node.Id], peers);
        _healAt = Now + (Options.Timing.StaleNodeTimeout * 2);
        _partitions++;
        Trace($"{node.Id} recorded the split and is cut off from its own cluster until {(_healAt.Value - Start).TotalMilliseconds} ms");
    }

    public void Dispose()
    {
        foreach (var node in Nodes)
        {
            node.Dispose();
        }
    }

    /// <summary>
    /// Moves the clock one step, then steps every node that is up, in node order.
    /// </summary>
    private void StepAll()
    {
        _time.Advance(Options.Step);
        foreach (var node in Nodes)
        {
            if (!node.IsUp && node.RestartAt <= Now)
            {
                Trace($"{node.Id} restarts");
                node.RestartAt = null;
                node.Start(Now, NewRandom());
            }

            // A node's own sends may be delivered at once, so wait before each node, not once per step.
            WaitForDeliveries();
            node.Step(Now);
        }
    }

    private void Chaos()
    {
        var up = Nodes.Where(n => n.IsUp).ToList();
        if (up.Count > 0 && _random.NextDouble() < 0.2)
        {
            Propose(up[_random.Next(up.Count)]);
        }

        if (up.Count > 0 && _random.NextDouble() < 0.2)
        {
            // Ids come from a counter, so that a seed replays the same run.
            _reads++;
            up[_random.Next(up.Count)].Read(new Guid(_reads, 0, 0, new byte[8]), Now);
        }

        if (_random.NextDouble() < 1.0 / 400)
        {
            // A client process stops and another starts: the old session expires.
            var leaving = _clients[_random.Next(_clients.Count)];
            _clients.Remove(leaving);
            AddClient();
            Trace($"client {leaving.Id} leaves");
        }

        if (up.Count > 0 && _random.NextDouble() < Options.CrashesPerSecond * Options.Step.TotalSeconds)
        {
            // Half the crashes hit a leader, to force elections.
            var leaders = up.Where(n => n.Machine!.Role == RaftRole.Leader).ToList();
            var node = leaders.Count > 0 && _random.NextDouble() < 0.5
                ? leaders[_random.Next(leaders.Count)]
                : up[_random.Next(up.Count)];
            var downtime = TimeSpan.FromMilliseconds(_random.Next(10, (int)Options.MaxDowntime.TotalMilliseconds + 1));
            Trace($"{node.Id} crashes for {downtime.TotalMilliseconds} ms");
            node.Crash();
            node.RestartAt = Now + downtime;
            _crashes++;
        }

        if (_random.NextDouble() < 1.0 / 200 && Nodes.FirstOrDefault(n => n.IsUp && n.Machine is { Role: RaftRole.Leader }) is { } leader)
        {
            if (leader.TransferLeadership(Now))
            {
                Trace($"{leader.Id} hands leadership to {leader.Machine!.TransferTarget}");
                _transfers++;
            }
        }

        if (Options.SlowOutage)
        {
            CutOffNextNode();
        }
        else if (_random.NextDouble() < 1.0 / 150 && Nodes.FirstOrDefault(n => n.IsUp && n.Machine is { Role: RaftRole.Leader }) is { } changer)
        {
            ChangeMembership(changer);
        }

        // In a slow outage no node leaves on its own: a graceful leave may shrink the cluster below
        // the floor, which only stale removal must respect.
        if (!Options.SlowOutage && _random.NextDouble() < 1.0 / 600)
        {
            Leave();
        }

        // In a slow outage the outage owns the links: random partitions would heal them.
        if (!Options.SlowOutage && _healAt is null && _random.NextDouble() < 1.0 / 400)
        {
            var side = Nodes.Where(_ => _random.NextDouble() < 0.5).Select(n => n.Id).ToList();
            if (side.Count > 0 && side.Count < Nodes.Count)
            {
                Hub.Partition(side, Nodes.Select(n => n.Id).Except(side));
                _healAt = Now + TimeSpan.FromMilliseconds(_random.Next(100, 4000));
                _partitions++;
                Trace($"partition {string.Join(',', side)} from the rest until {(_healAt.Value - Start).TotalMilliseconds} ms");
            }
        }
        else if (_healAt <= Now)
        {
            Hub.HealPartitions();
            _healAt = null;
            Trace("partition healed");
        }

        if (_random.NextDouble() < 1.0 / 1000)
        {
            ChangeFaults();
        }
    }

    /// <summary>
    /// Has a random client propose through <paramref name="node"/> if it leads: a retry of one of
    /// its recent proposals, with the same id and command, or a new one.
    /// </summary>
    private LogEntry? Propose(SimNode node)
    {
        if (node.Machine is not { Role: RaftRole.Leader } || node.Incarnation == _quietIncarnation)
        {
            return null;
        }

        var client = _clients[_random.Next(_clients.Count)];
        if (client.Retryable() is { Count: > 0 } retryable && _random.NextDouble() < 0.3)
        {
            var (id, command) = retryable[_random.Next(retryable.Count)];
            if (client.Retry(id) is { } header)
            {
                _retries++;
                return node.Propose(header, command, Now);
            }
        }

        var payload = Encoding.UTF8.GetBytes($"command {_proposals + 1} via {node.Id}");
        _proposals++;
        return node.Propose(client.Next(payload), payload, Now);
    }

    /// <summary>
    /// Has the leader add a node that is not a member, or remove a member (possibly itself). The
    /// leader refuses while an earlier change is not committed.
    /// </summary>
    private void ChangeMembership(SimNode leader)
    {
        var configuration = leader.Machine!.Configuration;
        var outsiders = Nodes.Where(n => n.Incarnation == leader.Incarnation && !configuration.IsMember(n.Id) && !configuration.IsTombstoned(n.Id)).ToList();
        // In a split bootstrap a member of the cluster that gives way may give up its identity on its
        // own, like a crash: keep the MinVoters floor of 3 voters, as stale removal does.
        var members = Nodes.Where(n => configuration.IsMember(n.Id)
            && !(SecondConfiguration is not null && configuration.IsVoter(n.Id) && configuration.Voters.Count <= 3)).ToList();
        if (outsiders.Count == 0 && members.Count == 0)
        {
            return;
        }

        var add = outsiders.Count > 0 && (_random.NextDouble() < 0.5 || members.Count <= 1);
        var node = add ? outsiders[_random.Next(outsiders.Count)] : members[_random.Next(members.Count)];
        var action = add ? MembershipAction.AddVoter : MembershipAction.Remove;
        var outcome = leader.ChangeMembership(node.Id, action, Now);
        if (outcome == MembershipOutcome.Accepted)
        {
            _membershipChanges++;
        }

        Trace($"{leader.Id} is asked to {(add ? "add" : "remove")} {node.Id}: {outcome}, configuration now {leader.Machine?.Configuration}");

        // Half the removed nodes are down when their removal commits, so they come back later with
        // their old disk and must be told then.
        if (!add && outcome == MembershipOutcome.Accepted && node != leader && node.IsUp && _random.NextDouble() < 0.5)
        {
            var downtime = TimeSpan.FromMilliseconds(_random.Next(10, (int)Options.MaxDowntime.TotalMilliseconds + 1));
            Trace($"{node.Id} crashes for {downtime.TotalMilliseconds} ms as it is removed");
            node.Crash();
            node.RestartAt = Now + downtime;
            _crashes++;
        }
    }

    /// <summary>
    /// In a slow broker outage, cuts one more node off from every other node once the interval has
    /// passed, until every node is cut off.
    /// </summary>
    private void CutOffNextNode()
    {
        if (Now < _nextOutage)
        {
            return;
        }

        _nextOutage = Now + Options.OutageInterval;
        var connected = Nodes.Where(n => !_cutOff.Contains(n.Id)).ToList();
        if (connected.Count == 0)
        {
            return;
        }

        var node = connected[_random.Next(connected.Count)];
        _cutOff.Add(node.Id);
        foreach (var other in Nodes.Where(n => n != node))
        {
            Hub.BlockLink(node.Id, other.Id);
            Hub.BlockLink(other.Id, node.Id);
        }

        Trace($"outage: {node.Id} loses the broker ({_cutOff.Count} of {Nodes.Count} cut off)");
    }

    /// <summary>
    /// Has a node leave the cluster gracefully: the leader half the time, so it must hand
    /// leadership over first, otherwise any node that runs, member or not. A node that is the only
    /// voter it knows of cannot leave, as <see cref="RaftNode.LeaveAsync"/> refuses it.
    /// </summary>
    private void Leave()
    {
        var candidates = Nodes.Where(n => n.Machine is { IsLeaving: false } machine
            && !(machine.Configuration.Voters.Count == 1 && machine.Configuration.IsVoter(n.Id))).ToList();
        var leaders = candidates.Where(n => n.Machine!.Role == RaftRole.Leader).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var node = leaders.Count > 0 && _random.NextDouble() < 0.5
            ? leaders[_random.Next(leaders.Count)]
            : candidates[_random.Next(candidates.Count)];
        Trace($"{node.Id} ({node.Machine!.Role}) starts leaving");
        node.StartLeaving(Now);
        _leaves++;
    }

    /// <summary>
    /// A leaving node learned that its removal committed.
    /// </summary>
    public void OnLeft(SimNode node)
    {
        LeavesDone++;
        if (node.LeftAsLeader)
        {
            LeaderLeavesDone++;
            LeaderHandovers += node.HandedOver ? 1 : 0;
        }

        Trace($"{node.Id} left the cluster{(node.LeftAsLeader ? " after leading" : string.Empty)}");
    }

    private void AddClient()
    {
        var id = new Guid(_random.NextInt64().ToString("x16", CultureInfo.InvariantCulture) + _random.NextInt64().ToString("x16", CultureInfo.InvariantCulture));
        var client = new SimClient(id, Options.Timing.ProposalRetryWindow, _time);
        _clients.Add(client);
        _allClients.Add(client.Id, client);
    }

    private void ChangeFaults()
    {
        var maxDelay = TimeSpan.FromMilliseconds(_random.Next(1, 31));
        Hub.Faults = new FaultPolicy
        {
            LossProbability = _random.NextDouble() * 0.2,
            DuplicateProbability = _random.NextDouble() * 0.1,
            ReorderProbability = _random.NextDouble() * 0.2,
            MinDelay = maxDelay / 4,
            MaxDelay = maxDelay,
        };
        Trace($"faults: {Hub.Faults}");
    }

    /// <summary>
    /// Heals the network, restarts every node and checks liveness: within
    /// <see cref="SimulationOptions.RecoveryLimit"/> a leader commits one more command and every
    /// member of its configuration applies it, and, with automatic membership, every node is a
    /// voter of the leader's committed configuration.
    /// </summary>
    private void Recover()
    {
        Trace("recovery: network healed, every node up");
        Hub.HealPartitions();
        _healAt = null;
        _cutOff.Clear();
        Hub.Faults = new FaultPolicy { MinDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(10) };
        foreach (var node in Nodes.Where(n => !n.IsUp))
        {
            node.RestartAt = Now;
        }

        var limit = Now + Options.RecoveryLimit;
        if (SecondConfiguration is not null)
        {
            RecoverSplit(limit);
            return;
        }

        LogEntry? marker = null;
        ClusterConfiguration? members = null;
        while (Now < limit)
        {
            StepAll();
            if (marker is not null)
            {
                // Nodes removed from the cluster no longer receive the log.
                // An entry the node's snapshot covers is the committed one.
                if (Nodes.Where(n => members!.IsMember(n.Id)).All(n => n.AppliedIndex >= marker.Index
                    && (n.Machine!.Log.TermAt(marker.Index) ?? Checker.CommittedTermAt(marker.Index)) == marker.Term))
                {
                    // With automatic membership, every node also ends up a voter: spares and nodes
                    // that rejoined under a new id after their removal were added on their own.
                    if (!Options.Replication.AutoMembership || AllVoters())
                    {
                        return;
                    }

                    continue;
                }

                // A new leader may have replaced the command before it committed: propose it again.
                var replaced = Checker.CommittedTermAt(marker.Index) is { } term && term != marker.Term;
                if (replaced || Nodes.Where(n => members!.IsMember(n.Id)).All(n => n.Machine!.Log.TermAt(marker.Index) != marker.Term))
                {
                    marker = null;
                }
            }

            if (marker is null && Nodes.Where(n => n.Machine!.Role == RaftRole.Leader).ToList() is [var leader])
            {
                members = leader.Machine!.Configuration;
                marker = Propose(leader);
            }
        }

        var unjoined = Options.Replication.AutoMembership && !AllVoters() ? " Not every node became a voter on its own." : string.Empty;
        var states = string.Join("; ", Nodes.Select(n => $"{n.Id}: {n.Machine!.Role} term {n.Machine.CurrentTerm}, log {n.Machine.Log.LastIndex}, applied {n.AppliedIndex}, leaving {n.Machine.IsLeaving}, commit {n.Machine.CommitIndex}, base {n.Machine.Log.FirstIndex}, {n.Machine.Configuration}"));
        Fail(InvariantChecker.Liveness, $"the healed cluster did not apply a new command on every member within {Options.RecoveryLimit.TotalSeconds} s (marker {marker}).{unjoined} {states}");
    }

    /// <summary>
    /// Cuts the two clusters of a split bootstrap off from each other for up to 8 s, so that they
    /// form apart and may apply commands before they hear each other; in half the runs the cluster
    /// whose set sorts last gets no commands, so that it can dissolve.
    /// </summary>
    private void StartSplit(ClusterConfiguration second)
    {
        Hub.Partition(Configuration.Voters.Union(Nodes.Select(n => n.Id).Except(second.Voters)), second.Voters);
        _healAt = Now + TimeSpan.FromMilliseconds(_random.Next(0, 8000));
        _partitions++;
        var later = NodeIdSetComparer.Instance.Compare(Configuration.Voters, second.Voters) < 0 ? second : Configuration;
        if (_random.NextDouble() < 0.5)
        {
            _quietIncarnation = RaftNode.IncarnationOf(later);
        }

        Trace($"second cluster {string.Join(',', second.Voters)} cut off until {(_healAt.Value - Start).TotalMilliseconds} ms; {(_quietIncarnation is null ? "both clusters get" : "only the first-sorting cluster gets")} commands");
    }

    /// <summary>
    /// Checks that a split bootstrap ends within <paramref name="limit"/>: either one cluster is
    /// left, with every node a voter of its leader's committed configuration, or every node of the
    /// cluster whose set sorts last reports the split from the first one: its cluster recorded it,
    /// or the node is cut off from its own leader and may hold data, so it can't decide alone.
    /// </summary>
    private void RecoverSplit(DateTimeOffset limit)
    {
        while (Now < limit)
        {
            StepAll();
            var incarnations = Nodes.Select(n => n.Incarnation).Distinct().ToList();
            if (incarnations.Count == 1)
            {
                if (AllVoters())
                {
                    return;
                }

                continue;
            }

            var first = incarnations.OrderBy(i => ConfigurationOf(i).Voters, NodeIdSetComparer.Instance).First();
            if (Nodes.Where(n => n.Incarnation != first).All(n => n.ReportsSplitFrom(first)))
            {
                return;
            }
        }

        var states = string.Join("; ", Nodes.Select(n => $"{n.Id} of {n.Incarnation[..6]}: {n.Machine!.Role} term {n.Machine.CurrentTerm}, applied {n.AppliedIndex}, recorded {n.SplitState.Recorded.Count}, {n.Machine.Configuration}"));
        Fail(InvariantChecker.SplitReported, $"the split bootstrap was neither resolved nor reported within {Options.RecoveryLimit.TotalSeconds} s. {states}");
    }

    /// <summary>
    /// Gets whether there is one leader and every node is a voter of its committed configuration.
    /// </summary>
    private bool AllVoters() =>
        Nodes.Where(n => n.Machine!.Role == RaftRole.Leader).ToList() is [var leader]
        && Nodes.All(n => leader.Machine!.CommittedConfiguration.IsVoter(n.Id));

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
}

/// <summary>
/// A simulation run broke a Raft invariant. The message names the seed and the last events.
/// </summary>
internal sealed class SimulationFailure(string invariant, int seed, string message) : Exception(message)
{
    public string Invariant { get; } = invariant;

    public int Seed { get; } = seed;
}
