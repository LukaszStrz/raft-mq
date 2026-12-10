using System.Collections.Concurrent;
using System.Text;
using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// The applier loop, <see cref="IRaftNode.ProposeAsync"/>, events and status: the acceptance
/// criteria of T12.
/// </summary>
public sealed class ApplierTests
{
    private static readonly ClusterConfiguration OneVoter = new([A], [], []);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Proposal_returns_the_result_of_applying_it()
    {
        await using var kit = new NodeTestKit();
        var state = new KeyValueStateMachine();
        var node = await StartSingleAsync(kit, state);

        var first = await ProposeAsync(node, KeyValueStateMachine.SetCommand("k", "v1"u8));
        var second = await ProposeAsync(node, KeyValueStateMachine.SetCommand("k", "v2"u8));

        first.ToArray().Should().BeEmpty("the key had no value before");
        second.ToArray().Should().Equal("v1"u8.ToArray(), "a set returns the previous value");
        state.TryGetValue("k", out var value).Should().BeTrue();
        value.ToArray().Should().Equal("v2"u8.ToArray());

        var status = node.GetStatus();
        status.Should().BeEquivalentTo(new
        {
            Id = A,
            Role = RaftRole.Leader,
            LeaderId = (NodeId?)A,
            LastLogIndex = 3L,
            CommitIndex = 3L,
            AppliedIndex = 3L,
        });
        status.Configuration.Should().Be(OneVoter);
    }

    [Fact]
    public async Task Follower_refuses_proposals_and_names_the_leader()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit);
        var leader = kit.Leaders.Single();
        var follower = kit.Nodes.First(n => !n.IsLeader);

        var propose = () => follower.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        (await propose.Should().ThrowAsync<NotLeaderException>()).Which.LeaderId.Should().Be(leader.Id);
    }

    [Fact]
    public async Task Proposal_too_large_for_one_batch_is_refused()
    {
        await using var kit = new NodeTestKit();
        var node = await StartSingleAsync(kit, new KeyValueStateMachine());

        var propose = () => node.ProposeAsync(new byte[RaftReplicationOptions.Default.MaxBatchBytes], TestContext.Current.CancellationToken);

        await propose.Should().ThrowAsync<ArgumentException>();
        node.GetStatus().LastLogIndex.Should().Be(1, "nothing was appended");
    }

    [Fact]
    public async Task Exception_from_apply_is_the_proposals_outcome_and_later_commands_still_apply()
    {
        await using var kit = new NodeTestKit();
        var state = new KeyValueStateMachine();
        var node = await StartSingleAsync(kit, state);

        var malformed = () => ProposeAsync(node, new byte[] { 99 });
        await malformed.Should().ThrowAsync<FormatException>();

        await ProposeAsync(node, KeyValueStateMachine.SetCommand("k", "v"u8));
        state.Count.Should().Be(1);
        node.AppliedIndex.Should().Be(3, "the failed command counts as applied");
    }

    [Fact]
    public async Task Slow_apply_does_not_delay_heartbeats()
    {
        await using var kit = new NodeTestKit();
        var machines = new[] { new RecordingStateMachine(), new RecordingStateMachine(), new RecordingStateMachine() };
        await StartThreeAsync(kit, machines);
        var leader = kit.Leaders.Single();
        var term = leader.Term;
        foreach (var machine in machines)
        {
            machine.Block();
        }

        var index = leader.GetStatus().LastLogIndex + 1;
        var proposal = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.CommitIndex >= index), Limit, "the command commits while every apply is blocked");

        await kit.RunForAsync(Timing.ElectionTimeoutMax * 5);

        kit.Leaders.Should().ContainSingle().Which.Should().BeSameAs(leader, "heartbeats kept flowing while the applies were stuck");
        kit.Nodes.Should().AllSatisfy(n =>
        {
            n.Term.Should().Be(term, "no follower timed out");
            n.AppliedIndex.Should().BeLessThan(index);
        });
        proposal.IsCompleted.Should().BeFalse("the result waits for the apply");

        foreach (var machine in machines)
        {
            machine.Release();
        }

        (await proposal.WaitAsync(Limit, TestContext.Current.CancellationToken)).ToArray().Should().BeEmpty();
        await NodeTestKit.EventuallyAsync(() => kit.Nodes.All(n => n.AppliedIndex == index), "every node applies once released");
    }

    [Fact]
    public async Task Event_handler_that_waits_on_a_proposal_does_not_deadlock()
    {
        await using var kit = new NodeTestKit();
        var state = new KeyValueStateMachine();
        var result = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var node = await kit.StartAsync(A, OneVoter, stateMachine: state);
        node.LeaderChanged += (_, e) =>
        {
            if (e.Leader == node.Id)
            {
                try
                {
                    // Blocks the event thread until the command is applied.
                    result.TrySetResult(node.ProposeAsync(KeyValueStateMachine.SetCommand("elected", "yes"u8)).GetAwaiter().GetResult());
                }
                catch (Exception ex)
                {
                    result.TrySetException(ex);
                }
            }
        };

        await kit.RunUntilAsync(() => node.IsLeader, Limit, "the single voter elects itself");

        await result.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        state.TryGetValue("elected", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Every_node_applies_the_same_commands_in_the_same_order(int seed)
    {
        await using var kit = new NodeTestKit();
        var machines = new[] { new RecordingStateMachine(), new RecordingStateMachine(), new RecordingStateMachine() };
        await StartThreeAsync(kit, machines, seed);
        var leader = kit.Leaders.Single();

        var proposals = Enumerable.Range(0, 20)
            .Select(i => leader.ProposeAsync(KeyValueStateMachine.SetCommand($"k{i % 5}", Encoding.UTF8.GetBytes($"v{i}")), TestContext.Current.CancellationToken))
            .ToList();
        await kit.RunUntilAsync(() => proposals.All(p => p.IsCompleted), Limit, "every proposal completes");
        await Task.WhenAll(proposals);
        var last = leader.GetStatus().CommitIndex;
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.AppliedIndex == last), Limit, "every node learns the commit index and applies up to it");

        var applied = machines[0].Applied;
        applied.Should().HaveCount(20);
        machines.Should().AllSatisfy(m =>
        {
            m.Applied.Select(e => (e.Index, e.Term, Payload: Convert.ToHexString(e.Payload.Span)))
                .Should().Equal(applied.Select(e => (e.Index, e.Term, Payload: Convert.ToHexString(e.Payload.Span))));
            m.Items.Select(i => (i.Key, Convert.ToHexString(i.Value.Span)))
                .Should().Equal(machines[0].Items.Select(i => (i.Key, Convert.ToHexString(i.Value.Span))));
        });
        machines[0].Items.Keys.Should().Equal("k0", "k1", "k2", "k3", "k4");
    }

    [Fact]
    public async Task Cancelled_wait_reports_an_unknown_outcome_and_the_command_still_applies()
    {
        await using var kit = new NodeTestKit();
        var state = new RecordingStateMachine();
        var node = await StartSingleAsync(kit, state);
        state.Block();
        using var cancel = new CancellationTokenSource();

        var proposal = node.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), cancel.Token);
        await NodeTestKit.EventuallyAsync(() => node.CommitIndex == 2, "the command commits");
        await cancel.CancelAsync();

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
        state.Release();
        await NodeTestKit.EventuallyAsync(() => state.Applied.Count == 1, "the committed command applies anyway");
    }

    [Fact]
    public async Task Proposal_cancelled_before_the_call_proposes_nothing()
    {
        await using var kit = new NodeTestKit();
        var node = await StartSingleAsync(kit, new KeyValueStateMachine());

        var propose = () => node.ProposeAsync(new byte[] { 1 }, new CancellationToken(canceled: true));

        await propose.Should().ThrowAsync<OperationCanceledException>();
        node.GetStatus().LastLogIndex.Should().Be(1);
    }

    [Fact]
    public async Task Disposing_the_node_reports_waiting_proposals_as_unknown()
    {
        await using var kit = new NodeTestKit();
        var state = new RecordingStateMachine();
        var node = await StartSingleAsync(kit, state);
        state.Block();

        var proposal = node.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        await NodeTestKit.EventuallyAsync(() => node.CommitIndex == 2, "the command commits");
        await node.DisposeAsync();

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
        var again = () => node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await again.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Proposal_of_a_deposed_leader_reports_an_unknown_outcome()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit);
        var old = kit.Leaders.Single();
        var others = kit.Nodes.Where(n => n != old).Select(n => n.Id).ToList();
        kit.Hub.Partition([old.Id], others);

        var proposal = old.ProposeAsync(KeyValueStateMachine.SetCommand("lost", "v"u8), TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => kit.Leaders.Any(n => n != old) && !old.IsLeader, Limit, "the majority elects a new leader");
        var fresh = kit.Leaders.Single();
        await ProposeAsync(fresh, KeyValueStateMachine.SetCommand("kept", "v"u8));
        kit.Hub.HealPartitions();

        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the old leader learns its entry was replaced");
        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
    }

    [Fact]
    public async Task Events_follow_the_role_and_leader_in_order()
    {
        await using var kit = new NodeTestKit();
        var roles = new ConcurrentQueue<RoleChangedEventArgs>();
        var leaders = new ConcurrentQueue<LeaderChangedEventArgs>();
        var node = await kit.StartAsync(A, OneVoter);
        node.RoleChanged += (sender, e) =>
        {
            sender.Should().BeSameAs(node);
            roles.Enqueue(e);
        };
        node.LeaderChanged += (_, e) => leaders.Enqueue(e);

        await kit.RunUntilAsync(() => node.IsLeader, Limit, "the single voter elects itself");
        await NodeTestKit.EventuallyAsync(() => !leaders.IsEmpty && roles.LastOrDefault()?.Role == RaftRole.Leader, "the events arrive");

        roles.First().PreviousRole.Should().Be(RaftRole.Follower);
        roles.Zip(roles.Skip(1)).Should().AllSatisfy(pair => pair.Second.PreviousRole.Should().Be(pair.First.Role, "events arrive in order"));
        roles.Last().Term.Should().Be(node.Term);
        leaders.Should().ContainSingle().Which.Should().BeEquivalentTo(new LeaderChangedEventArgs(null, A, node.Term));
    }

    [Fact]
    public async Task Throwing_handler_does_not_stop_later_events()
    {
        await using var kit = new NodeTestKit();
        var leaders = new ConcurrentQueue<LeaderChangedEventArgs>();
        var node = await kit.StartAsync(A, OneVoter);
        node.RoleChanged += (_, _) => throw new InvalidOperationException("handler bug");
        node.LeaderChanged += (_, e) => leaders.Enqueue(e);

        await kit.RunUntilAsync(() => node.IsLeader, Limit, "the single voter elects itself");

        await NodeTestKit.EventuallyAsync(() => leaders.Count == 1, "the leader event is raised after the failed role events");
    }

    private static async Task<RaftNode> StartSingleAsync(NodeTestKit kit, IStateMachine stateMachine)
    {
        var node = await kit.StartAsync(A, OneVoter, stateMachine: stateMachine);
        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, Limit, "the single voter elects itself and commits its no-op");
        await NodeTestKit.EventuallyAsync(() => node.AppliedIndex == 1, "the no-op applies");
        return node;
    }

    private static async Task StartThreeAsync(NodeTestKit kit, IReadOnlyList<IStateMachine>? machines = null, int seed = 1)
    {
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: (seed * 10) + i, stateMachine: machines?[i]);
        }

        await kit.RunUntilAsync(
            () => kit.Leaders.Count() == 1 && kit.Nodes.All(n => n.LeaderId == kit.Leaders.Single().Id && n.CommitIndex >= 1),
            Limit,
            "three nodes elect a leader and commit its no-op");
    }

    private static Task<ReadOnlyMemory<byte>> ProposeAsync(RaftNode node, byte[] command) =>
        node.ProposeAsync(command, TestContext.Current.CancellationToken).WaitAsync(Limit, TestContext.Current.CancellationToken);

    /// <summary>
    /// A <see cref="KeyValueStateMachine"/> that records the entries it applies and whose applies
    /// can be held back.
    /// </summary>
    private sealed class RecordingStateMachine : IStateMachine
    {
        private readonly KeyValueStateMachine _inner = new();
        private readonly ConcurrentQueue<LogEntry> _applied = new();
        private readonly Lock _lock = new();
        private TaskCompletionSource _gate = Open();

        public IReadOnlyList<LogEntry> Applied => [.. _applied];

        public System.Collections.Immutable.ImmutableSortedDictionary<string, ReadOnlyMemory<byte>> Items => _inner.Items;

        public void Block()
        {
            lock (_lock)
            {
                if (_gate.Task.IsCompleted)
                {
                    _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        public void Release()
        {
            lock (_lock)
            {
                _gate.TrySetResult();
            }
        }

        public async ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken)
        {
            Task gate;
            lock (_lock)
            {
                gate = _gate.Task;
            }

            await gate.WaitAsync(cancellationToken);
            var result = await _inner.ApplyAsync(entry, cancellationToken);
            _applied.Enqueue(entry);
            return result;
        }

        public ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken) =>
            _inner.CreateSnapshotAsync(destination, cancellationToken);

        public ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken) =>
            _inner.RestoreSnapshotAsync(source, cancellationToken);

        private static TaskCompletionSource Open()
        {
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            open.SetResult();
            return open;
        }
    }
}
