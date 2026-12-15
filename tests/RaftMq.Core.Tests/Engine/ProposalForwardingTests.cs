using System.Text;
using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Proposals on a node that is not the leader: forwarding to the leader, the leader's answers and
/// <see cref="NotLeaderException"/> when forwarding is off or no leader is known (T14).
/// </summary>
public sealed class ProposalForwardingTests
{
    private static readonly ClusterConfiguration OneVoter = new([A], [], []);
    private static readonly string ThreeVotersIncarnation = RaftNode.IncarnationOf(ThreeVoters);
    private static readonly string OneVoterIncarnation = RaftNode.IncarnationOf(OneVoter);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly Guid Client = Guid.Parse("5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f");

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Proposal_on_a_follower_applies_once_and_returns_the_result(int seed)
    {
        await using var kit = new NodeTestKit();
        var states = new[] { new KeyValueStateMachine(), new KeyValueStateMachine(), new KeyValueStateMachine() };
        await StartThreeAsync(kit, seed, states);
        var follower = kit.Nodes.First(n => !n.IsLeader);

        var first = await ProposeAsync(kit, follower, KeyValueStateMachine.SetCommand("k", "v1"u8));
        var second = await ProposeAsync(kit, follower, KeyValueStateMachine.SetCommand("k", "v2"u8));

        first.ToArray().Should().BeEmpty("the key had no value before");
        second.ToArray().Should().Equal("v1"u8.ToArray(), "a set returns the previous value");
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.AppliedIndex == 3), Limit, "every node applies both commands");
        kit.Nodes.Should().AllSatisfy(n => n.GetStatus().LastLogIndex.Should().Be(3, "each command is appended once, after the no-op"));
        states.Should().AllSatisfy(s => s.Items.Should().ContainSingle().Which.Value.ToArray().Should().Equal("v2"u8.ToArray()));
        follower.PendingForwardCount.Should().Be(0);
    }

    [Fact]
    public async Task Forwarding_disabled_throws_NotLeaderException_with_the_leader_id()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, seed: 1, configure: b => b.WithProposalForwarding(false));
        var leader = kit.Leaders.Single();
        var follower = kit.Nodes.First(n => !n.IsLeader);

        var propose = () => follower.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        (await propose.Should().ThrowAsync<NotLeaderException>()).Which.LeaderId.Should().Be(leader.Id);
        await kit.SettleAsync();
        leader.GetStatus().LastLogIndex.Should().Be(1, "nothing was forwarded");
    }

    [Fact]
    public async Task Proposal_without_a_known_leader_throws_NotLeaderException_without_an_id()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, ThreeVoters);

        var propose = () => node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        (await propose.Should().ThrowAsync<NotLeaderException>()).Which.LeaderId.Should().BeNull();
    }

    [Fact]
    public async Task Exception_from_the_leaders_apply_is_thrown_on_the_follower()
    {
        await using var kit = new NodeTestKit();
        await StartThreeAsync(kit, seed: 1);
        var follower = kit.Nodes.First(n => !n.IsLeader);

        var malformed = () => ProposeAsync(kit, follower, new byte[] { 99 });

        var thrown = (await malformed.Should().ThrowAsync<RemoteApplyException>()).Which;
        thrown.ExceptionType.Should().Be(typeof(FormatException).FullName);
        thrown.Message.Should().NotBeNullOrEmpty();
        await ProposeAsync(kit, follower, KeyValueStateMachine.SetCommand("k", "v"u8));
    }

    [Fact]
    public async Task Leader_applies_a_forwarded_command_and_answers_with_the_result()
    {
        await using var kit = new NodeTestKit();
        var leader = await StartSingleAsync(kit);
        var peer = await kit.StartPeerAsync(B);
        var id = new ProposalId(Client, 1);

        await peer.SendAsync(A, 0, new ForwardProposal(id, 0, KeyValueStateMachine.SetCommand("k", "v"u8)), OneVoterIncarnation);
        await kit.RunUntilAsync(() => peer.ReceivedBodies<ForwardProposalResult>().Any(), Limit, "the leader answers once applied");

        var answer = peer.ReceivedBodies<ForwardProposalResult>().Single();
        (answer.ProposalId, answer.Status, answer.LeaderId).Should().Be((id, ForwardProposalStatus.Applied, (NodeId?)null));
        answer.Result.ToArray().Should().BeEmpty("the key had no value before");
        leader.AppliedIndex.Should().Be(2);
    }

    [Fact]
    public async Task Leader_answers_Failed_with_the_exception_and_Rejected_for_an_oversized_command()
    {
        await using var kit = new NodeTestKit();
        var leader = await StartSingleAsync(kit);
        var peer = await kit.StartPeerAsync(B);

        await peer.SendAsync(A, 0, new ForwardProposal(new ProposalId(Client, 1), 0, new byte[] { 99 }), OneVoterIncarnation);
        await peer.SendAsync(A, 0, new ForwardProposal(new ProposalId(Client, 2), 0, new byte[RaftReplicationOptions.Default.MaxBatchBytes]), OneVoterIncarnation);
        await kit.RunUntilAsync(() => peer.ReceivedBodies<ForwardProposalResult>().Count() == 2, Limit, "the leader answers both");

        var answers = peer.ReceivedBodies<ForwardProposalResult>().ToDictionary(r => r.ProposalId.Sequence);
        answers[1].Status.Should().Be(ForwardProposalStatus.Failed);
        Encoding.UTF8.GetString(answers[1].Result.Span).Should().StartWith(typeof(FormatException).FullName + "\n");
        answers[2].Status.Should().Be(ForwardProposalStatus.Rejected);
        leader.GetStatus().LastLogIndex.Should().Be(2, "only the malformed command was appended");
    }

    [Fact]
    public async Task Follower_answers_a_forward_with_NotLeader_and_the_leader_it_knows()
    {
        await using var kit = new NodeTestKit();
        await StartFollowerOfAsync(kit, B);
        var other = await kit.StartPeerAsync(C);
        var id = new ProposalId(Client, 1);

        await other.SendAsync(A, 1, new ForwardProposal(id, 0, new byte[] { 1 }), ThreeVotersIncarnation);
        await NodeTestKit.EventuallyAsync(() => other.ReceivedBodies<ForwardProposalResult>().Any(), "the follower answers at once");

        other.ReceivedBodies<ForwardProposalResult>().Single().Should().BeEquivalentTo(
            new { ProposalId = id, Status = ForwardProposalStatus.NotLeader, LeaderId = (NodeId?)B });
    }

    [Fact]
    public async Task NotLeader_answer_throws_NotLeaderException_with_the_leader_it_names()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        var forward = await ReceiveForwardAsync(leader);
        await leader.SendAsync(A, 1, new ForwardProposalResult(forward.ProposalId, ForwardProposalStatus.NotLeader, default, C), ThreeVotersIncarnation);

        var wait = () => proposal;
        (await wait.Should().ThrowAsync<NotLeaderException>()).Which.LeaderId.Should().Be(C);
        forward.Command.ToArray().Should().Equal(1);
    }

    [Fact]
    public async Task Rejected_answer_reports_an_unknown_outcome_and_answers_from_other_nodes_are_ignored()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);
        var impostor = await kit.StartPeerAsync(C);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        var forward = await ReceiveForwardAsync(leader);
        await impostor.SendAsync(A, 1, new ForwardProposalResult(forward.ProposalId, ForwardProposalStatus.Applied, default, null), ThreeVotersIncarnation);
        await kit.SettleAsync();
        proposal.IsCompleted.Should().BeFalse("only the node the command went to can answer it");

        await leader.SendAsync(A, 1, new ForwardProposalResult(forward.ProposalId, ForwardProposalStatus.Rejected, default, null), ThreeVotersIncarnation);

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
    }

    [Fact]
    public async Task Forward_without_an_answer_reports_an_unknown_outcome_after_the_message_ttl()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await ReceiveForwardAsync(leader);
        var ttl = RaftTimingOptions.Default.ElectionTimeoutMax * 2;
        for (var elapsed = TimeSpan.Zero; elapsed < ttl - RaftTimingOptions.Default.HeartbeatInterval; elapsed += RaftTimingOptions.Default.HeartbeatInterval)
        {
            // Keep the follower following B, so only the TTL can end the wait.
            await leader.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
            kit.Time.Advance(RaftTimingOptions.Default.HeartbeatInterval);
            await kit.SettleAsync();
        }

        proposal.IsCompleted.Should().BeFalse("the TTL has not passed yet");
        await leader.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
        kit.Time.Advance(RaftTimingOptions.Default.HeartbeatInterval * 2);
        await kit.SettleAsync();

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
        node.LeaderId.Should().Be(B);
        node.PendingForwardCount.Should().Be(0);
    }

    [Fact]
    public async Task Leader_change_reports_an_unknown_outcome_for_forwards_to_the_old_leader()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);
        var successor = await kit.StartPeerAsync(C);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await ReceiveForwardAsync(leader);
        await successor.SendAsync(A, 2, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
        node.LeaderId.Should().Be(C);
    }

    [Fact]
    public async Task Forward_survives_a_pre_vote_and_completes_with_the_leaders_later_answer()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        var forward = await ReceiveForwardAsync(leader);
        await PreVoteAsync(kit, node);

        proposal.IsCompleted.Should().BeFalse("a pre-vote keeps the term, so the leader may still answer");
        node.PendingForwardCount.Should().Be(1);
        await leader.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
        await leader.SendAsync(A, 1, new ForwardProposalResult(forward.ProposalId, ForwardProposalStatus.Applied, "done"u8.ToArray(), null), ThreeVotersIncarnation);

        (await proposal).ToArray().Should().Equal("done"u8.ToArray());
        node.LeaderId.Should().Be(B);
        node.Term.Should().Be(1);
        node.PendingForwardCount.Should().Be(0);
    }

    [Fact]
    public async Task Forward_kept_through_a_pre_vote_fails_once_the_term_moves_on()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);
        var candidate = await kit.StartPeerAsync(C);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await ReceiveForwardAsync(leader);
        await PreVoteAsync(kit, node);
        proposal.IsCompleted.Should().BeFalse();

        await candidate.SendAsync(A, 2, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), ThreeVotersIncarnation);

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
        node.Term.Should().Be(2);
        node.LeaderId.Should().BeNull();
        node.PendingForwardCount.Should().Be(0);
    }

    [Fact]
    public async Task Forward_kept_through_a_pre_vote_fails_at_the_message_ttl_without_an_answer()
    {
        await using var kit = new NodeTestKit();
        var (node, leader) = await StartFollowerOfAsync(kit, B);

        var proposal = node.ProposeAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await ReceiveForwardAsync(leader);
        await PreVoteAsync(kit, node);
        proposal.IsCompleted.Should().BeFalse();

        // Nobody answers the pre-vote, so A keeps pre-voting in term 1 until the TTL ends the wait.
        kit.Time.Advance(RaftTimingOptions.Default.ElectionTimeoutMax * 2);
        await kit.SettleAsync();

        var wait = () => proposal;
        await wait.Should().ThrowAsync<ProposalOutcomeUnknownException>();
        node.Term.Should().Be(1);
        node.PendingForwardCount.Should().Be(0);
    }

    /// <summary>
    /// Lets node A miss its leader's heartbeats until it starts a pre-vote, which clears the leader
    /// but keeps the term.
    /// </summary>
    private static async Task PreVoteAsync(NodeTestKit kit, RaftNode node)
    {
        kit.Time.Advance(RaftTimingOptions.Default.ElectionTimeoutMax);
        await kit.SettleAsync();
        node.Role.Should().Be(RaftRole.PreCandidate);
        node.LeaderId.Should().BeNull();
        node.Term.Should().Be(1);
    }

    private static async Task<RaftNode> StartSingleAsync(NodeTestKit kit)
    {
        var node = await kit.StartAsync(A, OneVoter);
        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, Limit, "the single voter elects itself and commits its no-op");
        return node;
    }

    /// <summary>
    /// Starts node A of <see cref="ThreeVoters"/> as a follower of a scripted <paramref name="leaderId"/> in term 1.
    /// </summary>
    private static async Task<(RaftNode Node, ScriptedPeer Leader)> StartFollowerOfAsync(NodeTestKit kit, NodeId leaderId)
    {
        var node = await kit.StartAsync(A, ThreeVoters);
        var leader = await kit.StartPeerAsync(leaderId);
        await leader.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
        await NodeTestKit.EventuallyAsync(() => node.LeaderId == leaderId, "the heartbeat makes A follow the peer");
        return (node, leader);
    }

    private static async Task<ForwardProposal> ReceiveForwardAsync(ScriptedPeer leader)
    {
        await NodeTestKit.EventuallyAsync(() => leader.ReceivedBodies<ForwardProposal>().Any(), "the follower forwards the command");
        return leader.ReceivedBodies<ForwardProposal>().Single();
    }

    private static async Task StartThreeAsync(NodeTestKit kit, int seed, KeyValueStateMachine[]? machines = null, Action<RaftNodeBuilder>? configure = null)
    {
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: (seed * 10) + i, stateMachine: machines?[i], configure: configure);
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
}
