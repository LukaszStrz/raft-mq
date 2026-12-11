using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Engine;

/// <summary>
/// The metrics and traces a node reports (T30).
/// </summary>
public sealed class RaftNodeTelemetryTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Gauges_report_each_nodes_term_role_and_indexes()
    {
        using var meters = new TestMeterFactory();
        await using var kit = new NodeTestKit();
        var ids = await StartThreeAsync(kit, meters);
        var leader = kit.Leaders.Single();
        await ProposeAsync(kit, leader, KeyValueStateMachine.SetCommand("k", "v"u8));
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.AppliedIndex == 2), Limit, "every node applies the command");

        var meter = meters.Meter;
        using var term = new MetricCollector<long>(meter, "raftmq.node.term");
        using var role = new MetricCollector<int>(meter, "raftmq.node.role");
        using var commit = new MetricCollector<long>(meter, "raftmq.log.commit_index");
        using var applied = new MetricCollector<long>(meter, "raftmq.log.applied_index");
        using var last = new MetricCollector<long>(meter, "raftmq.log.last_index");
        using var entries = new MetricCollector<long>(meter, "raftmq.log.entries");
        term.RecordObservableInstruments();
        role.RecordObservableInstruments();
        commit.RecordObservableInstruments();
        applied.RecordObservableInstruments();
        last.RecordObservableInstruments();
        entries.RecordObservableInstruments();

        foreach (var id in ids)
        {
            var node = kit.Nodes.Single(n => n.Id == id);
            Of(term, id).Should().ContainSingle().Which.Value.Should().Be(node.Term);
            Of(commit, id).Should().ContainSingle().Which.Value.Should().Be(2);
            Of(applied, id).Should().ContainSingle().Which.Value.Should().Be(2);
            Of(last, id).Should().ContainSingle().Which.Value.Should().Be(2);
            Of(entries, id).Should().ContainSingle().Which.Value.Should().Be(2, "nothing was snapshotted");

            var roles = Of(role, id).ToDictionary(m => (string)m.Tags["raftmq.role"]!, m => m.Value);
            roles.Should().HaveCount(5, "every role is reported, 1 for the node's own and 0 for the others");
            roles.Values.Sum().Should().Be(1);
            roles[node.IsLeader ? "leader" : "follower"].Should().Be(1);
        }

        Of(term, ids[0]).Single().Tags["raftmq.cluster"].Should().Be(NodeTestKit.Cluster);
    }

    [Fact]
    public async Task Stopped_nodes_are_no_longer_reported()
    {
        using var meters = new TestMeterFactory();
        await using var kit = new NodeTestKit();
        var ids = await StartThreeAsync(kit, meters);
        await kit.StopAsync(kit.Nodes.Single(n => n.Id == ids[0]));

        using var term = new MetricCollector<long>(meters.Meter, "raftmq.node.term");
        term.RecordObservableInstruments();

        term.GetMeasurementSnapshot().Select(m => m.Tags["raftmq.node"]).Should().BeEquivalentTo(new[] { ids[1].ToString(), ids[2].ToString() });
    }

    [Fact]
    public async Task Counters_report_elections_and_messages_by_type()
    {
        using var meters = new TestMeterFactory();
        using var elections = new MetricCollector<long>(meters.Meter, "raftmq.elections");
        using var sent = new MetricCollector<long>(meters.Meter, "raftmq.messages.sent");
        using var received = new MetricCollector<long>(meters.Meter, "raftmq.messages.received");
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, meters);
        var leader = kit.Leaders.Single();

        Of(elections, leader.Id).Sum(m => m.Value).Should().BeGreaterThanOrEqualTo(1, "the leader won an election it started");
        var leaderSent = Of(sent, leader.Id).ToList();
        leaderSent.Should().Contain(m => (string)m.Tags["raftmq.message.type"]! == "request_vote");
        leaderSent.Should().Contain(m => (string)m.Tags["raftmq.message.type"]! == "append_entries");
        leaderSent.Should().Contain(m => (string)m.Tags["raftmq.message.type"]! == "announce", "discovery broadcasts count too");
        Of(received, leader.Id).Should().Contain(m => (string)m.Tags["raftmq.message.type"]! == "append_entries_result");
        var follower = kit.Nodes.First(n => !n.IsLeader);
        Of(received, follower.Id).Should().Contain(m => (string)m.Tags["raftmq.message.type"]! == "append_entries");
    }

    [Fact]
    public async Task Dropped_messages_are_counted_with_their_reason()
    {
        using var meters = new TestMeterFactory();
        using var dropped = new MetricCollector<long>(meters.Meter, "raftmq.messages.dropped");
        await using var kit = new NodeTestKit();
        var self = NodeId.New();
        var node = await kit.StartAsync(self, new ClusterConfiguration([self], [], []), configure: b => b.UseMeterFactory(meters));
        var peer = await kit.StartPeerAsync(NodeId.New());
        await using var raw = new InMemoryTransport(kit.Hub);
        await raw.StartAsync(new TransportContext(NodeTestKit.Cluster, NodeId.New(), static _ => default), TestContext.Current.CancellationToken);

        await raw.SendAsync(self, "not json"u8.ToArray(), TestContext.Current.CancellationToken);
        await peer.SendAsync(self, 1, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), "another-incarnation");
        await NodeTestKit.EventuallyAsync(() => dropped.GetMeasurementSnapshot().Count >= 2, "both messages are dropped");

        var reasons = Of(dropped, node.Id).ToDictionary(m => (string)m.Tags["raftmq.drop.reason"]!);
        reasons.Should().ContainKey("malformed").WhoseValue.Tags.Should().NotContainKey("raftmq.message.type", "the type of an unreadable message is unknown");
        reasons.Should().ContainKey("other_incarnation").WhoseValue.Tags["raftmq.message.type"].Should().Be("request_vote");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Proposal_duration_is_recorded_with_its_outcome(bool onFollower)
    {
        using var meters = new TestMeterFactory();
        using var duration = new MetricCollector<double>(meters.Meter, "raftmq.proposal.duration");
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, meters);
        var node = onFollower ? kit.Nodes.First(n => !n.IsLeader) : kit.Leaders.Single();

        await ProposeAsync(kit, node, KeyValueStateMachine.SetCommand("k", "v"u8));
        var failing = () => ProposeAsync(kit, node, [99]);
        await failing.Should().ThrowAsync<Exception>("the state machine rejects a malformed command");

        var outcomes = Of(duration, node.Id).ToList();
        outcomes.Select(m => m.Tags["raftmq.proposal.outcome"]).Should().Equal("applied", "failed");
        outcomes.Should().AllSatisfy(m => m.Value.Should().BeGreaterThanOrEqualTo(0));
    }

    [Fact]
    public async Task Proposal_with_no_leader_is_recorded_as_not_leader_or_unknown()
    {
        using var meters = new TestMeterFactory();
        using var duration = new MetricCollector<double>(meters.Meter, "raftmq.proposal.duration");
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, meters);
        var leader = kit.Leaders.Single();
        var follower = kit.Nodes.First(n => !n.IsLeader);

        // The leader is gone; the follower forwards to it until the forward times out.
        await kit.StopAsync(leader);
        var proposal = follower.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the forward ends");
        await proposal.Invoking(p => p).Should().ThrowAsync<Exception>();

        Of(duration, follower.Id).Should().ContainSingle()
            .Which.Tags["raftmq.proposal.outcome"].Should().BeOneOf("not_leader", "unknown");
    }

    [Fact]
    public async Task Proposal_on_the_leader_is_traced_from_append_to_commit()
    {
        using var activities = new ActivityCollector();
        using var meters = new TestMeterFactory();
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, meters);
        var leader = kit.Leaders.Single();

        using var parent = new Activity("caller").Start();
        var proposal = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        Activity.Current.Should().BeSameAs(parent, "the proposal's activity does not leak into the caller's context");
        parent.Stop();
        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the proposal completes");
        await proposal;

        var activity = activities.Of(leader.Id).Should().ContainSingle().Subject;
        activity.OperationName.Should().Be("raftmq.propose");
        activity.ParentSpanId.Should().Be(parent.SpanId, "the proposal is traced within the caller's trace");
        activity.GetTagItem("raftmq.proposal.outcome").Should().Be("applied");
        activity.Status.Should().Be(ActivityStatusCode.Unset);
        activity.Events.Select(e => e.Name).Should().Equal("raftmq.appended", "raftmq.committed");
        activity.Events.First().Tags.Should().Contain(new KeyValuePair<string, object?>("raftmq.log.index", 2L));
    }

    [Fact]
    public async Task Forwarded_proposal_is_traced_on_the_follower_and_the_leader()
    {
        using var activities = new ActivityCollector();
        using var meters = new TestMeterFactory();
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, meters);
        var leader = kit.Leaders.Single();
        var follower = kit.Nodes.First(n => !n.IsLeader);

        await ProposeAsync(kit, follower, KeyValueStateMachine.SetCommand("k", "v"u8));
        await NodeTestKit.EventuallyAsync(() => activities.Of(leader.Id).Any(), "the leader's activity stops once it answered");

        var local = activities.Of(follower.Id).Should().ContainSingle().Subject;
        local.OperationName.Should().Be("raftmq.propose");
        local.Events.Select(e => e.Name).Should().Equal("raftmq.forwarded");
        local.Events.Single().Tags.Should().Contain(new KeyValuePair<string, object?>("raftmq.leader", leader.Id.ToString()));

        var remote = activities.Of(leader.Id).Should().ContainSingle().Subject;
        remote.OperationName.Should().Be("raftmq.propose.forwarded");
        remote.Kind.Should().Be(ActivityKind.Server);
        remote.ParentSpanId.Should().Be(default(ActivitySpanId), "the forward carries no trace context");
        remote.GetTagItem("raftmq.proposal.id").Should().Be(local.GetTagItem("raftmq.proposal.id"));
        remote.GetTagItem("raftmq.proposal.from").Should().Be(follower.Id.ToString());
        remote.Events.Select(e => e.Name).Should().Equal("raftmq.appended", "raftmq.committed");
    }

    [Fact]
    public async Task Failed_proposal_activity_has_error_status()
    {
        using var activities = new ActivityCollector();
        using var meters = new TestMeterFactory();
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, meters);
        var leader = kit.Leaders.Single();

        var failing = () => ProposeAsync(kit, leader, [99]);
        await failing.Should().ThrowAsync<FormatException>();

        var activity = activities.Of(leader.Id).Should().ContainSingle().Subject;
        activity.Status.Should().Be(ActivityStatusCode.Error);
        activity.GetTagItem("raftmq.proposal.outcome").Should().Be("failed");
        activity.GetTagItem("error.type").Should().Be(typeof(FormatException).FullName);
    }

    private static IEnumerable<CollectedMeasurement<T>> Of<T>(MetricCollector<T> collector, NodeId node)
        where T : struct =>
        collector.GetMeasurementSnapshot().Where(m => Equals(m.Tags["raftmq.node"], node.ToString()));

    /// <summary>
    /// Starts three voters with fresh ids, so that traces from other tests (which share the
    /// process-wide activity source) never match them, and waits for a leader.
    /// </summary>
    private static async Task<NodeId[]> StartThreeAsync(NodeTestKit kit, IMeterFactory meters)
    {
        var ids = new[] { NodeId.New(), NodeId.New(), NodeId.New() };
        var configuration = new ClusterConfiguration(ids, [], []);
        for (var i = 0; i < ids.Length; i++)
        {
            await kit.StartAsync(ids[i], configuration, seed: 10 + i, configure: b => b.UseMeterFactory(meters));
        }

        await kit.RunUntilAsync(
            () => kit.Leaders.Count() == 1 && kit.Nodes.All(n => n.LeaderId == kit.Leaders.Single().Id && n.CommitIndex >= 1),
            Limit,
            "three nodes elect a leader and commit its no-op");
        return ids;
    }

    private static async Task<ReadOnlyMemory<byte>> ProposeAsync(NodeTestKit kit, RaftNode node, byte[] command)
    {
        var proposal = node.ProposeAsync(command, TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the proposal completes");
        return await proposal;
    }

    /// <summary>
    /// Hands out one meter per name, as the host's meter factory does, and disposes them at the end.
    /// </summary>
    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly ConcurrentDictionary<string, Meter> _meters = new();

        public Meter Meter => Create(new MeterOptions(RaftMqDiagnostics.MeterName));

        public Meter Create(MeterOptions options) =>
            _meters.GetOrAdd(options.Name, _ => new Meter(new MeterOptions(options.Name) { Version = options.Version, Scope = this }));

        public void Dispose()
        {
            foreach (var meter in _meters.Values)
            {
                meter.Dispose();
            }
        }
    }

    /// <summary>
    /// Collects the raft-mq activities that stop while it listens.
    /// </summary>
    private sealed class ActivityCollector : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ActivityListener _listener;

        public ActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RaftMqDiagnostics.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IEnumerable<Activity> Of(NodeId node) =>
            _stopped.Where(a => Equals(a.GetTagItem("raftmq.node"), node.ToString()));

        public void Dispose() => _listener.Dispose();
    }
}
