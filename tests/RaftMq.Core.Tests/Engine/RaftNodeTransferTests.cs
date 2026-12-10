using RaftMq.Engine;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Leadership transfer on running nodes: the hand-over, the proposals that wait for it, and the
/// fallback when it does not finish.
/// </summary>
public sealed class RaftNodeTransferTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Transfer_completes_within_one_election_timeout_in_a_healthy_cluster(int seed)
    {
        await using var kit = new NodeTestKit();
        var leader = await StartClusterAsync(kit, seed);

        var started = kit.Time.GetUtcNow();
        var transfer = leader.TransferLeadershipAsync(cancellationToken: TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(
            () => transfer.IsCompleted && kit.Leaders.Count() == 1,
            Timing.ElectionTimeoutMin,
            "the transfer and the new leader's election finish within one election timeout");

        (kit.Time.GetUtcNow() - started).Should().BeLessThan(Timing.ElectionTimeoutMin);
        (await transfer).Should().BeTrue();
        var next = kit.Leaders.Single();
        next.Should().NotBeSameAs(leader);
        next.Term.Should().Be(leader.Term);
    }

    [Fact]
    public async Task Proposal_made_during_a_transfer_fails_with_NotLeader_once_leadership_moved()
    {
        await using var kit = new NodeTestKit();
        var leader = await StartClusterAsync(kit, seed: 4);
        var followers = kit.Nodes.Where(n => n != leader).ToList();

        // Hold the followers' inbound until the proposal is in the leader's loop. Otherwise the
        // in-memory transport can finish the whole hand-over before the proposal gets there, and it
        // is then forwarded to the new leader like any proposal made on a follower.
        followers.ForEach(f => kit.Hub.PauseNode(f.Id));
        var transfer = leader.TransferLeadershipAsync(cancellationToken: TestContext.Current.CancellationToken);
        var proposal = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        await kit.SettleAsync();
        proposal.IsCompleted.Should().BeFalse("the proposal waits while the transfer is in progress");
        leader.IsLeader.Should().BeTrue();

        followers.ForEach(f => kit.Hub.ResumeNode(f.Id));
        await kit.RunUntilAsync(() => proposal.IsCompleted, Timing.ElectionTimeoutMin, "the paused proposal ends with the transfer");

        (await transfer).Should().BeTrue();
        await proposal.Invoking(p => p).Should().ThrowAsync<NotLeaderException>();
    }

    [Fact]
    public async Task Transfer_that_cannot_finish_is_abandoned_and_paused_local_and_forwarded_proposals_go_ahead()
    {
        await using var kit = new NodeTestKit();
        var leader = await StartClusterAsync(kit, seed: 5);
        var target = kit.Nodes.First(n => n != leader);

        // The target never hears from the leader again. The other follower keeps the leader's quorum
        // and refuses the target's PreVotes, because it still hears from the leader.
        kit.Hub.BlockLink(leader.Id, target.Id);
        var transfer = leader.TransferLeadershipAsync(target.Id, TestContext.Current.CancellationToken);
        var proposal = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        var other = kit.Nodes.Single(n => n != leader && n != target);
        var forwarded = other.ProposeAsync(KeyValueStateMachine.SetCommand("f", "v"u8), TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => transfer.IsCompleted, Timing.ElectionTimeoutMax, "the transfer gives up after the shortest election timeout");

        (await transfer).Should().BeFalse();
        leader.IsLeader.Should().BeTrue();
        await kit.RunUntilAsync(() => proposal.IsCompleted && forwarded.IsCompleted, Timing.ElectionTimeoutMax, "the paused proposals are proposed once the transfer is abandoned");
        await proposal;
        await forwarded;
    }

    [Fact]
    public async Task Forwarded_proposal_paused_by_a_transfer_keeps_its_proposal_id()
    {
        await using var kit = new NodeTestKit();
        var storages = new Dictionary<NodeId, InMemoryStorage>();
        var leader = await StartClusterAsync(kit, seed: 5, storages);
        var target = kit.Nodes.First(n => n != leader);
        kit.Hub.BlockLink(leader.Id, target.Id);
        var transfer = leader.TransferLeadershipAsync(target.Id, TestContext.Current.CancellationToken);
        var local = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken);
        var other = kit.Nodes.Single(n => n != leader && n != target);
        var forwarded = other.ProposeAsync(KeyValueStateMachine.SetCommand("f", "v"u8), TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => local.IsCompleted && forwarded.IsCompleted, Timing.ElectionTimeoutMax * 2, "the paused proposals go ahead once the transfer is abandoned");
        (await transfer).Should().BeFalse();
        await local;
        await forwarded;

        var entries = await storages[leader.Id].ReadAsync(1, 100, TestContext.Current.CancellationToken);
        var clients = entries.Where(e => e.Kind == LogEntryKind.Command)
            .Select(e => ProposalHeader.TryRead(e.Payload, out var header, out _) ? header.Id.ClientId : Guid.Empty)
            .ToList();
        clients.Should().HaveCount(2).And.OnlyHaveUniqueItems("the forwarded proposal keeps the id its own node gave it, so sessions can deduplicate it");
        clients.Should().NotContain(Guid.Empty);
    }

    [Fact]
    public async Task Transfer_on_a_follower_reports_at_once_that_it_does_not_lead()
    {
        await using var kit = new NodeTestKit();
        var leader = await StartClusterAsync(kit, seed: 6);
        var follower = kit.Nodes.First(n => n != leader);

        (await follower.TransferLeadershipAsync(cancellationToken: TestContext.Current.CancellationToken)).Should().BeTrue();
        leader.IsLeader.Should().BeTrue();
    }

    [Fact]
    public async Task Single_voter_has_no_one_to_hand_over_to()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, new ClusterConfiguration([A], [], []));
        await kit.RunUntilAsync(() => node.IsLeader, Timing.ElectionTimeoutMax * 2, "a single voter elects itself");

        var transfer = node.TransferLeadershipAsync(cancellationToken: TestContext.Current.CancellationToken);
        await kit.SettleAsync();

        (await transfer).Should().BeFalse();
        node.IsLeader.Should().BeTrue();
    }

    private static async Task<RaftNode> StartClusterAsync(NodeTestKit kit, int seed, Dictionary<NodeId, InMemoryStorage>? storages = null)
    {
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            InMemoryStorage? storage = null;
            if (storages is not null)
            {
                storages[id] = storage = new InMemoryStorage();
            }

            await kit.StartAsync(id, ThreeVoters, storage, seed: (seed * 10) + i);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "three nodes elect a leader");
        var leader = kit.Leaders.Single();
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.CommitIndex >= 1), TimeSpan.FromSeconds(5), "the leader's no-op commits everywhere");
        return leader;
    }
}
