using System.Collections.Concurrent;
using System.Text;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Transport.InMemory;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Exactly-once apply on running nodes (T15): a leader that receives a forwarded proposal twice,
/// out of order, or below its client's floor, and a cluster whose transport duplicates everything.
/// </summary>
public sealed class ReplicatedSessionTests
{
    private static readonly ClusterConfiguration OneVoter = new([A], [], []);
    private static readonly string OneVoterIncarnation = RaftNode.IncarnationOf(OneVoter);
    private static readonly string ThreeVotersIncarnation = RaftNode.IncarnationOf(ThreeVoters);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly Guid Client = Guid.Parse("5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f");

    [Fact]
    public async Task Leader_applies_a_duplicated_forward_once_and_answers_both_copies_with_its_result()
    {
        await using var kit = new NodeTestKit();
        var state = new CountingStateMachine();
        var leader = await StartSingleAsync(kit, state);
        var peer = await kit.StartPeerAsync(B);
        var forward = new ForwardProposal(new ProposalId(Client, 1), 0, "x"u8.ToArray());

        await peer.SendAsync(A, 0, forward, OneVoterIncarnation);
        await peer.SendAsync(A, 0, forward, OneVoterIncarnation);
        await kit.RunUntilAsync(() => peer.ReceivedBodies<ForwardProposalResult>().Count() == 2, Limit, "the leader answers both copies");

        state.Applied.Should().Equal("x");
        peer.ReceivedBodies<ForwardProposalResult>().Should().AllSatisfy(r =>
        {
            r.Status.Should().Be(ForwardProposalStatus.Applied);
            Encoding.UTF8.GetString(r.Result.Span).Should().Be("x#1", "the copy gets the cached result of the first apply");
        });
        leader.AppliedIndex.Should().Be(3, "both copies are in the log; the second is skipped when applied");
    }

    [Fact]
    public async Task Duplicate_of_a_failed_command_is_answered_Failed_without_applying_again()
    {
        await using var kit = new NodeTestKit();
        var state = new CountingStateMachine();
        await StartSingleAsync(kit, state);
        var peer = await kit.StartPeerAsync(B);
        var forward = new ForwardProposal(new ProposalId(Client, 1), 0, "fail"u8.ToArray());

        await peer.SendAsync(A, 0, forward, OneVoterIncarnation);
        await peer.SendAsync(A, 0, forward, OneVoterIncarnation);
        await kit.RunUntilAsync(() => peer.ReceivedBodies<ForwardProposalResult>().Count() == 2, Limit, "the leader answers both copies");

        state.Applied.Should().Equal("fail");
        peer.ReceivedBodies<ForwardProposalResult>().Should().AllSatisfy(r =>
        {
            r.Status.Should().Be(ForwardProposalStatus.Failed);
            Encoding.UTF8.GetString(r.Result.Span).Should().Be($"{typeof(FormatException).FullName}\nfail");
        });
    }

    [Fact]
    public async Task Reordered_forwards_apply_once_each_and_one_below_the_floor_is_skipped()
    {
        await using var kit = new NodeTestKit();
        var state = new CountingStateMachine();
        await StartSingleAsync(kit, state);
        var peer = await kit.StartPeerAsync(B);

        await peer.SendAsync(A, 0, new ForwardProposal(new ProposalId(Client, 2), 0, "b"u8.ToArray()), OneVoterIncarnation);
        await peer.SendAsync(A, 0, new ForwardProposal(new ProposalId(Client, 1), 0, "a"u8.ToArray()), OneVoterIncarnation);
        await peer.SendAsync(A, 0, new ForwardProposal(new ProposalId(Client, 4), 3, "d"u8.ToArray()), OneVoterIncarnation);
        await peer.SendAsync(A, 0, new ForwardProposal(new ProposalId(Client, 3), 1, "c"u8.ToArray()), OneVoterIncarnation);
        await kit.RunUntilAsync(() => peer.ReceivedBodies<ForwardProposalResult>().Count() == 4, Limit, "the leader answers all four");

        state.Applied.Should().Equal("b", "a", "d");
        var answers = peer.ReceivedBodies<ForwardProposalResult>().ToDictionary(r => r.ProposalId.Sequence, r => r.Status);
        answers[3].Should().Be(ForwardProposalStatus.Rejected, "3 is at or below the floor 3 that proposal 4 carried, so its outcome is unknown");
        answers.Where(a => a.Key != 3).Should().AllSatisfy(a => a.Value.Should().Be(ForwardProposalStatus.Applied));
    }

    [Fact]
    public async Task Follower_forwards_carry_the_floor_of_its_settled_proposals()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, ThreeVoters);
        var leader = await kit.StartPeerAsync(B);
        await leader.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
        await NodeTestKit.EventuallyAsync(() => node.LeaderId == B, "the heartbeat makes A follow the peer");

        var first = node.ProposeAsync("a"u8.ToArray(), TestContext.Current.CancellationToken);
        var second = node.ProposeAsync("b"u8.ToArray(), TestContext.Current.CancellationToken);
        await NodeTestKit.EventuallyAsync(() => leader.ReceivedBodies<ForwardProposal>().Count() == 2, "the follower forwards both");
        await leader.SendAsync(A, 1, Applied(leader.ReceivedBodies<ForwardProposal>().Last().ProposalId), ThreeVotersIncarnation);
        await second;
        var third = node.ProposeAsync("c"u8.ToArray(), TestContext.Current.CancellationToken);
        await NodeTestKit.EventuallyAsync(() => leader.ReceivedBodies<ForwardProposal>().Count() == 3, "the follower forwards the third");
        await leader.SendAsync(A, 1, Applied(leader.ReceivedBodies<ForwardProposal>().First().ProposalId), ThreeVotersIncarnation);
        await first;
        var fourth = node.ProposeAsync("d"u8.ToArray(), TestContext.Current.CancellationToken);
        await NodeTestKit.EventuallyAsync(() => leader.ReceivedBodies<ForwardProposal>().Count() == 4, "the follower forwards the fourth");

        var forwards = leader.ReceivedBodies<ForwardProposal>().ToList();
        forwards.Select(f => f.ProposalId.Sequence).Should().Equal(1, 2, 3, 4);
        forwards.Select(f => f.AckedUpTo).Should().Equal(
            [0, 0, 0, 2],
            "the floor passes 2 only once 1 settled too, and never passes the unsettled 3");
        forwards.Select(f => f.ProposalId.ClientId).Distinct().Should().ContainSingle();
        third.IsCompleted.Should().BeFalse();
        fourth.IsCompleted.Should().BeFalse();

        static ForwardProposalResult Applied(ProposalId id) => new(id, ForwardProposalStatus.Applied, default, null);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Every_command_applies_once_on_every_node_when_the_transport_duplicates_every_message(int seed)
    {
        await using var kit = new NodeTestKit();
        var states = new[] { new CountingStateMachine(), new CountingStateMachine(), new CountingStateMachine() };
        await StartThreeAsync(kit, states, seed);
        kit.Hub.Faults = new FaultPolicy { DuplicateProbability = 1 };
        var follower = kit.Nodes.First(n => !n.IsLeader);

        var expected = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var command = $"c{i}";
            expected.Add(command);
            var result = await ProposeAsync(kit, follower, Encoding.UTF8.GetBytes(command));
            Encoding.UTF8.GetString(result.Span).Should().Be($"{command}#1");
        }

        var last = kit.Leaders.Single().GetStatus().LastLogIndex;
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.AppliedIndex == last), Limit, "every node applies the whole log");
        states.Should().AllSatisfy(s => s.Applied.Should().Equal(expected, "each command applies once, in order"));
        last.Should().BeGreaterThan(6, "the leader appended the duplicated forwards too");
    }

    private static async Task<RaftNode> StartSingleAsync(NodeTestKit kit, IStateMachine state)
    {
        var node = await kit.StartAsync(A, OneVoter, stateMachine: state);
        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, Limit, "the single voter elects itself and commits its no-op");
        return node;
    }

    private static async Task StartThreeAsync(NodeTestKit kit, IStateMachine[] machines, int seed = 1)
    {
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: (seed * 10) + i, stateMachine: machines[i]);
        }

        await kit.RunUntilAsync(
            () => kit.Leaders.Count() == 1 && kit.Nodes.All(n => n.LeaderId == kit.Leaders.Single().Id && n.CommitIndex >= 1),
            Limit,
            "three nodes elect a leader and commit its no-op");
    }

    private static async Task<ReadOnlyMemory<byte>> ProposeAsync(NodeTestKit kit, RaftNode node, byte[] command)
    {
        var proposal = node.ProposeAsync(command, TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the proposal completes");
        return await proposal;
    }

    /// <summary>
    /// Records every command it applies, answers "command#n" where n counts the applies of that
    /// command, and throws <see cref="FormatException"/> for "fail".
    /// </summary>
    private sealed class CountingStateMachine : IStateMachine
    {
        private readonly ConcurrentQueue<string> _applied = new();

        public IReadOnlyList<string> Applied => [.. _applied];

        public ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken)
        {
            var command = Encoding.UTF8.GetString(entry.Payload.Span);
            _applied.Enqueue(command);
            if (command == "fail")
            {
                throw new FormatException("fail");
            }

            var count = _applied.Count(c => c == command);
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encoding.UTF8.GetBytes($"{command}#{count}"));
        }

        public ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
