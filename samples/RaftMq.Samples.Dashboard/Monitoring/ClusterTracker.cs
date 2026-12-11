using System.Globalization;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Monitoring;

/// <summary>
/// Turns each monitor round's <see cref="ClusterSample"/> into a <see cref="ClusterView"/>, and finds
/// what changed since the round before: elections, membership changes, nodes going silent, and node
/// processes starting, leaving, exiting or being killed. Not thread-safe: the monitor calls it from
/// one loop.
/// </summary>
internal sealed class ClusterTracker
{
    /// <summary>The most events the log keeps; older ones are dropped.</summary>
    public const int MaxEvents = 200;

    /// <summary>The most configurations the membership timeline keeps.</summary>
    public const int MaxTimeline = 50;

    private readonly TimeSpan _staleAfter;
    private readonly List<ClusterEvent> _events = [];
    private readonly List<MembershipEntry> _timeline = [];
    private readonly Dictionary<NodeId, string> _names = [];
    private readonly Dictionary<string, NodeProcessState> _processStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _networkPaused = new(StringComparer.Ordinal);
    private readonly HashSet<NodeId> _silent = [];
    private HashSet<NodeId>? _voters;
    private HashSet<NodeId>? _learners;
    private NodeId? _leader;
    private long _leaderTerm;

    /// <param name="staleAfter">
    /// How long a member may go unheard before the dashboard calls it stale. Nodes send a discovery
    /// heartbeat every second by default.
    /// </param>
    public ClusterTracker(TimeSpan staleAfter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(staleAfter, TimeSpan.Zero);
        _staleAfter = staleAfter;
    }

    public ClusterView Update(ClusterSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var at = sample.At;
        foreach (var process in sample.Processes)
        {
            _names[process.NodeId] = process.Name;
        }

        var processes = sample.Processes
            .GroupBy(static process => process.NodeId)
            .ToDictionary(static group => group.Key, static group => group.Last());
        var heard = sample.Heard.ToDictionary(static node => node.Id);
        var polls = MapPolls(sample, processes, heard);

        TrackProcesses(at, sample.Processes);

        // A node whose process is gone says nothing more, whatever the observer heard from it last.
        bool IsFresh(HeardNode node) =>
            at - node.LastSeen <= _staleAfter && !(processes.TryGetValue(node.Id, out var process) && !process.IsAlive);

        var statuses = polls
            .Where(static poll => poll.Value.Status is not null)
            .Select(static poll => (Id: poll.Key, Status: poll.Value.Status!))
            .ToList();
        var leaderStatus = statuses
            .Where(static entry => entry.Status.Role == nameof(RaftRole.Leader))
            .OrderByDescending(static entry => entry.Status.Term)
            .Select(static entry => entry.Status)
            .FirstOrDefault();

        // The configuration comes from the leader; without one, from the most up-to-date node that has one.
        var configSource = leaderStatus ?? statuses
            .Select(static entry => entry.Status)
            .Where(static status => status.Voters.Length > 0)
            .OrderByDescending(static status => status.Term)
            .ThenByDescending(static status => status.CommitIndex)
            .FirstOrDefault();
        if (configSource is { Voters.Length: > 0 })
        {
            TrackConfiguration(at, configSource);
        }

        var freshHeard = heard.Values.Where(IsFresh).ToList();
        var term = Math.Max(
            statuses.Select(static entry => entry.Status.Term).DefaultIfEmpty(0).Max(),
            freshHeard.Select(static node => node.Term).DefaultIfEmpty(0).Max());
        (NodeId Id, long Term)? leader = null;
        if (leaderStatus is not null && NodeId.TryParse(leaderStatus.Id, out var leaderId))
        {
            leader = (leaderId, leaderStatus.Term);
        }

        // The observer may hear a newer leader before its status endpoint answers.
        var heardLeader = freshHeard.Where(static node => node.IsLeader).OrderByDescending(static node => node.Term).FirstOrDefault();
        if (heardLeader is not null && (leader is null || heardLeader.Term > leader.Value.Term))
        {
            leader = (heardLeader.Id, heardLeader.Term);
        }

        TrackLeader(at, leader);
        TrackSilence(at, heard, processes, IsFresh);

        var rows = BuildRows(sample, processes, heard, polls, IsFresh);
        var keys = rows
            .SelectMany(static row => row.Items?.Keys ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        return new ClusterView(
            at,
            term,
            _leader,
            _leader is { } id ? NameOf(id) : null,
            rows,
            keys,
            [.. Enumerable.Reverse(_events)],
            [.. Enumerable.Reverse(_timeline)]);
    }

    /// <summary>The dashboard's name for a node: its process name, else the start of its id.</summary>
    public string NameOf(NodeId id) => _names.TryGetValue(id, out var name) ? name : id.ToString()[..8];

    /// <summary>Each poll, by the node it reached: the id in its status, else the node with that control URL.</summary>
    private static Dictionary<NodeId, PolledNode> MapPolls(
        ClusterSample sample,
        Dictionary<NodeId, NodeProcessInfo> processes,
        Dictionary<NodeId, HeardNode> heard)
    {
        var byUrl = new Dictionary<Uri, NodeId>();
        foreach (var node in heard.Values.Where(static node => node.ControlUrl is not null))
        {
            byUrl[node.ControlUrl!] = node.Id;
        }

        foreach (var process in processes.Values)
        {
            byUrl[process.ControlUrl] = process.NodeId;
        }

        var polls = new Dictionary<NodeId, PolledNode>();
        foreach (var poll in sample.Polled)
        {
            if (poll.Status is not null && NodeId.TryParse(poll.Status.Id, out var id))
            {
                polls[id] = poll;
            }
            else if (byUrl.TryGetValue(poll.ControlUrl, out id))
            {
                polls.TryAdd(id, poll);
            }
        }

        return polls;
    }

    private void TrackProcesses(DateTimeOffset at, IReadOnlyList<NodeProcessInfo> processes)
    {
        foreach (var process in processes)
        {
            if (_networkPaused.TryGetValue(process.Name, out var paused) && paused != process.NetworkPaused && process.IsAlive)
            {
                Add(at, ClusterEventKind.Process, process.NetworkPaused ? $"{process.Name}'s network paused" : $"{process.Name}'s network resumed");
            }

            _networkPaused[process.Name] = process.NetworkPaused;
            var known = _processStates.TryGetValue(process.Name, out var before);
            _processStates[process.Name] = process.State;
            if (known && before == process.State)
            {
                continue;
            }

            var text = (known ? before : (NodeProcessState?)null, process.State) switch
            {
                (null, NodeProcessState.Running) => $"{process.Name} started (pid {process.ProcessId})",
                (_, NodeProcessState.Stopping) => $"{process.Name} is leaving the cluster",
                (NodeProcessState.Stopping, NodeProcessState.Running) => $"{process.Name} did not leave: {process.LastError}",
                (_, NodeProcessState.Exited) => $"{process.Name} exited with code {process.ExitCode}",
                (_, NodeProcessState.Killed) => $"{process.Name} was killed",
                _ => null,
            };
            if (text is not null)
            {
                Add(at, ClusterEventKind.Process, text);
            }
        }
    }

    private void TrackConfiguration(DateTimeOffset at, NodeStatusReport status)
    {
        var voters = ParseIds(status.Voters);
        var learners = ParseIds(status.Learners);
        if (_voters is not null && _learners is not null && _voters.SetEquals(voters) && _learners.SetEquals(learners))
        {
            return;
        }

        List<string> changes = [];
        if (_voters is null || _learners is null)
        {
            changes.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Cluster has {voters.Count} voter{(voters.Count == 1 ? "" : "s")}: {Names(voters)}"));
        }
        else
        {
            foreach (var id in Sorted(voters.Except(_voters)))
            {
                changes.Add(_learners.Contains(id) ? $"{NameOf(id)} promoted to voter" : $"{NameOf(id)} joined as a voter");
            }

            foreach (var id in Sorted(learners.Except(_learners)))
            {
                changes.Add(_voters.Contains(id) ? $"{NameOf(id)} demoted to learner" : $"{NameOf(id)} joined as a learner");
            }

            foreach (var id in Sorted(_voters.Union(_learners).Except(voters).Except(learners)))
            {
                changes.Add($"{NameOf(id)} removed from the cluster");
            }
        }

        foreach (var change in changes)
        {
            Add(at, ClusterEventKind.Membership, change);
        }

        _voters = voters;
        _learners = learners;
        _timeline.Add(new MembershipEntry(
            at,
            status.Term,
            [.. Sorted(voters).Select(NameOf)],
            [.. Sorted(learners).Select(NameOf)],
            string.Join("; ", changes)));
        if (_timeline.Count > MaxTimeline)
        {
            _timeline.RemoveAt(0);
        }
    }

    private void TrackLeader(DateTimeOffset at, (NodeId Id, long Term)? leader)
    {
        if (leader is { } now)
        {
            if (_leader == now.Id && _leaderTerm == now.Term)
            {
                return;
            }

            Add(at, ClusterEventKind.Election, string.Create(
                CultureInfo.InvariantCulture,
                $"{NameOf(now.Id)} elected leader in term {now.Term}"));
            _leader = now.Id;
            _leaderTerm = now.Term;
        }
        else if (_leader is { } before)
        {
            Add(at, ClusterEventKind.Election, $"No leader: {NameOf(before)} no longer leads, waiting for an election");
            _leader = null;
        }
    }

    /// <summary>Notes members that go silent (killed, paused, cut off) and come back.</summary>
    private void TrackSilence(
        DateTimeOffset at,
        Dictionary<NodeId, HeardNode> heard,
        Dictionary<NodeId, NodeProcessInfo> processes,
        Func<HeardNode, bool> isFresh)
    {
        var members = (_voters ?? []).Union(_learners ?? []).ToHashSet();
        foreach (var id in Sorted(members))
        {
            var silent = IsSilent(id, heard, processes, isFresh);
            if (silent && _silent.Add(id))
            {
                var why = processes.TryGetValue(id, out var process) && !process.IsAlive
                    ? "its process is gone"
                    : string.Create(CultureInfo.InvariantCulture, $"not heard for {_staleAfter.TotalSeconds:0.#} s");
                Add(at, ClusterEventKind.Liveness, $"{NameOf(id)} went silent ({why})");
            }
            else if (!silent && _silent.Remove(id))
            {
                Add(at, ClusterEventKind.Liveness, $"{NameOf(id)} is heard again");
            }
        }

        _silent.IntersectWith(members);
    }

    /// <summary>
    /// A member is silent when its heartbeats stopped or its process is gone. One the observer never
    /// heard but whose process runs is not: the observer may simply have started later.
    /// </summary>
    private static bool IsSilent(
        NodeId id,
        Dictionary<NodeId, HeardNode> heard,
        Dictionary<NodeId, NodeProcessInfo> processes,
        Func<HeardNode, bool> isFresh)
    {
        if (processes.TryGetValue(id, out var process) && !process.IsAlive)
        {
            return true;
        }

        return heard.TryGetValue(id, out var node) && !isFresh(node);
    }

    private List<NodeRow> BuildRows(
        ClusterSample sample,
        Dictionary<NodeId, NodeProcessInfo> processes,
        Dictionary<NodeId, HeardNode> heard,
        Dictionary<NodeId, PolledNode> polls,
        Func<HeardNode, bool> isFresh)
    {
        // The dashboard's own processes first, in start order; then every other node it knows of.
        List<NodeId> order = [.. sample.Processes.Select(static process => process.NodeId).Distinct()];
        var others = new HashSet<NodeId>();
        others.UnionWith(_voters ?? []);
        others.UnionWith(_learners ?? []);
        others.UnionWith(polls.Keys);

        // A node heard once and long silent, outside the configuration, is of no interest any more.
        others.UnionWith(heard.Values.Where(isFresh).Select(static node => node.Id));
        others.ExceptWith(order);
        order.AddRange(Sorted(others));

        return [.. order.Select(id => BuildRow(
            id,
            processes.GetValueOrDefault(id),
            heard.GetValueOrDefault(id),
            polls.GetValueOrDefault(id),
            isFresh))];
    }

    private NodeRow BuildRow(NodeId id, NodeProcessInfo? process, HeardNode? heard, PolledNode? poll, Func<HeardNode, bool> isFresh)
    {
        var alive = process?.IsAlive ?? true;
        var fresh = heard is not null && isFresh(heard);
        var status = alive ? poll?.Status : null;
        var role = status?.Role
            ?? (!alive ? "—"
                : fresh && heard!.IsLeader ? nameof(RaftRole.Leader)
                : "unknown");
        NodeId? leaderId = status?.LeaderId is { } text && NodeId.TryParse(text, out var parsed) ? parsed : null;
        var silent = !alive || (heard is not null && !fresh);
        var member = _voters?.Contains(id) == true ? silent ? MemberState.Stale : MemberState.Voter
            : _learners?.Contains(id) == true ? MemberState.Learner
            : MemberState.NotMember;
        return new NodeRow(
            id,
            NameOf(id),
            process,
            role,
            status?.Term ?? heard?.Term,
            leaderId,
            status?.CommitIndex,
            status?.AppliedIndex,
            heard?.LastSeen,
            member,
            process?.ControlUrl ?? heard?.ControlUrl ?? poll?.ControlUrl,
            status?.IsDegraded ?? false,
            alive ? poll?.Error : null,
            alive ? poll?.Items : null);
    }

    private void Add(DateTimeOffset at, ClusterEventKind kind, string text)
    {
        _events.Add(new ClusterEvent(at, kind, text));
        if (_events.Count > MaxEvents)
        {
            _events.RemoveAt(0);
        }
    }

    private string Names(IEnumerable<NodeId> ids) => string.Join(", ", Sorted(ids).Select(NameOf));

    private IEnumerable<NodeId> Sorted(IEnumerable<NodeId> ids) =>
        ids.OrderBy(NameOf, StringComparer.Ordinal).ThenBy(static id => id);

    private static HashSet<NodeId> ParseIds(IEnumerable<string> ids) =>
        [.. ids.Select(static text => NodeId.TryParse(text, out var id) ? id : (NodeId?)null).OfType<NodeId>()];
}
