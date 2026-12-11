using RaftMq.Samples.Dashboard.Monitoring;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Tests;

public sealed class ClusterTrackerTests
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private readonly ClusterTracker _tracker = new(StaleAfter);
    private readonly TestNode _a = new("node-1", 1);
    private readonly TestNode _b = new("node-2", 2);
    private readonly TestNode _c = new("node-3", 3);
    private readonly TestNode _d = new("node-4", 4);

    [Fact]
    public void A_formed_cluster_shows_its_voters_and_leader()
    {
        var view = Update(Start, [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);

        view.Term.Should().Be(1);
        view.LeaderId.Should().Be(_a.Id);
        view.LeaderName.Should().Be("node-1");
        view.Nodes.Select(static row => row.Name).Should().Equal("node-1", "node-2", "node-3");
        view.Nodes.Should().AllSatisfy(static row => row.Member.Should().Be(MemberState.Voter));
        view.Nodes[0].Role.Should().Be("Leader");
        view.Nodes[1].Role.Should().Be("Follower");
        view.Nodes[1].LeaderId.Should().Be(_a.Id);
        view.Nodes[1].CommitIndex.Should().Be(5);
        Texts(view).Should().Equal(
            "node-1 elected leader in term 1",
            "Cluster has 3 voters: node-1, node-2, node-3",
            "node-3 started (pid 3)",
            "node-2 started (pid 2)",
            "node-1 started (pid 1)");
        view.Timeline.Should().ContainSingle().Which.Voters.Should().Equal("node-1", "node-2", "node-3");
    }

    [Fact]
    public void Killing_the_leader_shows_it_gone_and_the_new_election()
    {
        Update(Start, [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);
        _a.State = NodeProcessState.Killed;

        // The killed leader's last heartbeat is still fresh, but its process is gone.
        var gone = Update(Start.AddSeconds(1), [_a, _b, _c], leader: null, term: 1, voters: [_a, _b, _c], heardAt: Start);
        gone.LeaderId.Should().BeNull();
        gone.Nodes[0].Member.Should().Be(MemberState.Stale);
        gone.Nodes[0].Role.Should().Be("—");
        Texts(gone).Take(3).Should().Equal(
            "node-1 went silent (its process is gone)",
            "No leader: node-1 no longer leads, waiting for an election",
            "node-1 was killed");

        var elected = Update(Start.AddSeconds(2), [_a, _b, _c], leader: _b, term: 2, voters: [_a, _b, _c]);
        elected.LeaderName.Should().Be("node-2");
        elected.Term.Should().Be(2);
        Texts(elected)[0].Should().Be("node-2 elected leader in term 2");
    }

    [Fact]
    public void A_new_leader_heard_before_any_status_counts()
    {
        Update(Start, [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);

        // node-2 won term 2, but only its heartbeat says so yet; every status poll timed out.
        var heard = new List<HeardNode>
        {
            new(_a.Id, "inc", 1, true, Start.AddSeconds(1), null),
            new(_b.Id, "inc", 2, true, Start.AddSeconds(1), null),
        };
        var view = _tracker.Update(new ClusterSample(Start.AddSeconds(1), heard, [], [_a.Info, _b.Info, _c.Info]));

        view.LeaderName.Should().Be("node-2");
        Texts(view)[0].Should().Be("node-2 elected leader in term 2");
    }

    [Fact]
    public void Joins_promotions_and_removals_are_logged_and_kept_on_the_timeline()
    {
        Update(Start, [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);
        var joined = Update(Start.AddSeconds(1), [_a, _b, _c, _d], leader: _a, term: 1, voters: [_a, _b, _c], learners: [_d]);
        joined.Nodes[3].Member.Should().Be(MemberState.Learner);
        Texts(joined)[0].Should().Be("node-4 joined as a learner");

        var promoted = Update(Start.AddSeconds(2), [_a, _b, _c, _d], leader: _a, term: 1, voters: [_a, _b, _c, _d]);
        Texts(promoted)[0].Should().Be("node-4 promoted to voter");

        var removed = Update(Start.AddSeconds(3), [_a, _b, _c, _d], leader: _a, term: 1, voters: [_a, _b, _d]);
        Texts(removed)[0].Should().Be("node-3 removed from the cluster");
        removed.Nodes[2].Member.Should().Be(MemberState.NotMember);

        removed.Timeline.Select(static entry => entry.Change).Should().Equal(
            "node-3 removed from the cluster",
            "node-4 promoted to voter",
            "node-4 joined as a learner",
            "Cluster has 3 voters: node-1, node-2, node-3");
        removed.Timeline[0].Voters.Should().Equal("node-1", "node-2", "node-4");
    }

    [Fact]
    public void The_same_configuration_adds_nothing()
    {
        Update(Start, [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);
        var view = Update(Start.AddSeconds(1), [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);

        view.Timeline.Should().ContainSingle();
        view.Events.Should().HaveCount(5);
    }

    [Fact]
    public void A_voter_not_heard_for_a_while_is_stale_until_it_is_heard_again()
    {
        Update(Start, [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);

        // node-3's network is paused: its heartbeats stop and its status shows no leader.
        var silent = Update(Start.AddSeconds(4), [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c], heardAt: Start.AddSeconds(4), silent: _c);
        silent.Nodes[2].Member.Should().Be(MemberState.Stale);
        silent.Nodes[2].LastHeard.Should().Be(Start);
        Texts(silent)[0].Should().Be("node-3 went silent (not heard for 3 s)");

        var back = Update(Start.AddSeconds(5), [_a, _b, _c], leader: _a, term: 1, voters: [_a, _b, _c]);
        back.Nodes[2].Member.Should().Be(MemberState.Voter);
        Texts(back)[0].Should().Be("node-3 is heard again");
    }

    [Fact]
    public void Process_state_changes_are_logged()
    {
        Update(Start, [_a], leader: null, term: 0, voters: []);
        _a.State = NodeProcessState.Stopping;
        Texts(Update(Start, [_a], leader: null, term: 0, voters: []))[0].Should().Be("node-1 is leaving the cluster");
        _a.State = NodeProcessState.Running;
        _a.LastError = "Leave failed: boom";
        Texts(Update(Start, [_a], leader: null, term: 0, voters: []))[0].Should().Be("node-1 did not leave: Leave failed: boom");
        _a.NetworkPaused = true;
        Texts(Update(Start, [_a], leader: null, term: 0, voters: []))[0].Should().Be("node-1's network paused");
        _a.NetworkPaused = false;
        Texts(Update(Start, [_a], leader: null, term: 0, voters: []))[0].Should().Be("node-1's network resumed");
        _a.State = NodeProcessState.Exited;
        _a.ExitCode = 0;
        Texts(Update(Start, [_a], leader: null, term: 0, voters: []))[0].Should().Be("node-1 exited with code 0");
    }

    [Fact]
    public void Nodes_started_elsewhere_show_up_and_long_silent_strangers_do_not()
    {
        var external = NodeId.New();
        var stranger = NodeId.New();
        var url = new Uri("http://127.0.0.1:7001/");
        var heard = new List<HeardNode>
        {
            new(external, "", 0, false, Start, url),
            new(stranger, "", 0, false, Start.AddMinutes(-1), null),
        };
        var polled = new List<PolledNode>
        {
            new(url, null, null, "Connection refused"),
        };

        var view = _tracker.Update(new ClusterSample(Start, heard, polled, []));

        var row = view.Nodes.Should().ContainSingle().Subject;
        row.Id.Should().Be(external);
        row.Name.Should().Be(external.ToString()[..8]);
        row.Process.Should().BeNull();
        row.ControlUrl.Should().Be(url);
        row.PollError.Should().Be("Connection refused");
        row.CanWrite.Should().BeFalse();
        row.Member.Should().Be(MemberState.NotMember);
    }

    [Fact]
    public void Keys_are_the_union_over_all_nodes()
    {
        _a.Items = new Dictionary<string, string>(StringComparer.Ordinal) { ["b"] = "2", ["a"] = "1" };
        _b.Items = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "1" };

        var view = Update(Start, [_a, _b], leader: _a, term: 1, voters: [_a, _b]);

        view.Keys.Should().Equal("a", "b");
        view.Nodes[1].Items.Should().ContainKey("a").And.NotContainKey("b");
        view.Nodes[0].CanWrite.Should().BeTrue();
    }

    [Fact]
    public void The_event_log_keeps_the_latest_events()
    {
        var nodes = new List<TestNode>();
        for (var i = 0; i < ClusterTracker.MaxEvents + 10; i++)
        {
            nodes.Add(new TestNode($"n{i}", 100 + i));
        }

        var view = Update(Start, nodes, leader: null, term: 0, voters: []);

        view.Events.Should().HaveCount(ClusterTracker.MaxEvents);
        view.Events[0].Text.Should().StartWith($"n{ClusterTracker.MaxEvents + 9} started");
    }

    private ClusterView Update(
        DateTimeOffset at,
        IReadOnlyList<TestNode> nodes,
        TestNode? leader,
        long term,
        IReadOnlyList<TestNode> voters,
        IReadOnlyList<TestNode>? learners = null,
        DateTimeOffset? heardAt = null,
        TestNode? silent = null)
    {
        List<HeardNode> heard = [];
        List<PolledNode> polled = [];
        foreach (var node in nodes)
        {
            var lastSeen = node == silent ? Start : heardAt ?? at;
            heard.Add(new HeardNode(node.Id, "inc", term, node == leader, lastSeen, node.Url));
            if (node.State is NodeProcessState.Running or NodeProcessState.Stopping)
            {
                var status = new NodeStatusReport(
                    node.Id.ToString(),
                    node == leader ? "Leader" : "Follower",
                    term,
                    node == silent ? null : leader?.Id.ToString(),
                    [.. voters.Select(static voter => voter.Id.ToString())],
                    [.. (learners ?? []).Select(static learner => learner.Id.ToString())],
                    LastLogIndex: 5,
                    CommitIndex: 5,
                    AppliedIndex: 5,
                    IsDegraded: false,
                    SplitBootstrapIncarnations: [],
                    NetworkPaused: false);
                polled.Add(new PolledNode(node.Url, status, node.Items, null));
            }
        }

        return _tracker.Update(new ClusterSample(at, heard, polled, [.. nodes.Select(static node => node.Info)]));
    }

    private static List<string> Texts(ClusterView view) => [.. view.Events.Select(static e => e.Text)];

    private sealed class TestNode(string name, int pid)
    {
        public NodeId Id { get; } = NodeId.New();

        public Uri Url { get; } = new($"http://127.0.0.1:{6000 + pid}/");

        public NodeProcessState State { get; set; } = NodeProcessState.Running;

        public string? LastError { get; set; }

        public int? ExitCode { get; set; }

        public bool NetworkPaused { get; set; }

        public Dictionary<string, string> Items { get; set; } = new(StringComparer.Ordinal);

        public NodeProcessInfo Info => new(name, Id, pid, Url, State, NetworkPaused, Start, null, ExitCode, LastError, []);
    }
}
