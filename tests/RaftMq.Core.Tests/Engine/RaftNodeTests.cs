using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// The node loop and the durability barrier: the acceptance criteria of T11.
/// </summary>
public sealed class RaftNodeTests
{
    private static readonly string Incarnation = RaftNode.IncarnationOf(ThreeVoters);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Three_nodes_elect_one_leader(int seed)
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, ThreeVoters, seed: (seed * 10) + i);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1 && FollowersAgree(kit), TimeSpan.FromSeconds(30), "three nodes elect a leader");

        var leader = kit.Leaders.Single();
        var term = leader.Term;
        await kit.RunForAsync(Timing.ElectionTimeoutMax * 3);

        kit.Leaders.Should().ContainSingle().Which.Should().BeSameAs(leader, "a healthy leader keeps its leadership");
        kit.Nodes.Should().AllSatisfy(n =>
        {
            n.Term.Should().Be(term);
            n.LeaderId.Should().Be(leader.Id);
            n.CommitIndex.Should().BeGreaterThanOrEqualTo(1, "the leader's no-op commits");
        });
    }

    [Fact]
    public async Task Vote_grant_waits_until_the_vote_is_stored()
    {
        await using var kit = new NodeTestKit();
        var storage = new GatedStorage();
        var node = await kit.StartAsync(A, ThreeVoters, storage);
        var candidate = await kit.StartPeerAsync(B);
        storage.Block();

        await candidate.SendAsync(A, 1, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), Incarnation);
        await NodeTestKit.EventuallyAsync(() => node.Term == 1, "the node adopts the candidate's term at once");
        await kit.SettleAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);

        candidate.Received.Should().BeEmpty("the grant reveals a vote that is not stored yet");
        (await storage.LoadAsync(TestContext.Current.CancellationToken)).CurrentTerm.Should().Be(0);

        storage.Release();
        await NodeTestKit.EventuallyAsync(() => candidate.Received.Count > 0, "the grant leaves once the vote is stored");

        candidate.Received.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Term = 1L, Body = new RequestVoteResult(VoteGranted: true, PreVote: false) });
        var stored = await storage.LoadAsync(TestContext.Current.CancellationToken);
        (stored.CurrentTerm, stored.VotedFor).Should().Be((1L, (NodeId?)B));
    }

    [Fact]
    public async Task Append_success_waits_until_the_entries_are_stored()
    {
        await using var kit = new NodeTestKit();
        var storage = new GatedStorage();
        var node = await kit.StartAsync(A, ThreeVoters, storage);
        var leader = await kit.StartPeerAsync(B);

        await leader.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), Incarnation);
        await NodeTestKit.EventuallyAsync(() => leader.Received.Count == 1, "a heartbeat is answered once the term is stored");
        node.LeaderId.Should().Be(B);

        storage.Block();
        await leader.SendAsync(A, 1, new AppendEntries(0, 0, [Entry(1, 1), Entry(2, 1)], 0), Incarnation);
        await kit.SettleAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);

        leader.Received.Should().HaveCount(1, "the success acknowledges entries that are not stored yet");

        storage.Release();
        await NodeTestKit.EventuallyAsync(() => leader.Received.Count == 2, "the success leaves once the entries are stored");

        leader.ReceivedBodies<AppendEntriesResult>().Last().Should().Be(
            new AppendEntriesResult(Success: true, MatchIndex: 2, ConflictIndex: 0, ConflictTerm: 0));
        (await storage.LoadAsync(TestContext.Current.CancellationToken)).LastLogIndex.Should().Be(2);
    }

    [Fact]
    public async Task Leader_keeps_heartbeats_and_replication_flowing_while_its_storage_is_blocked()
    {
        await using var kit = new NodeTestKit();
        var storages = new Dictionary<NodeId, GatedStorage>();
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            storages[id] = new GatedStorage();
            await kit.StartAsync(id, ThreeVoters, storages[id], seed: i + 1);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1 && FollowersAgree(kit), TimeSpan.FromSeconds(30), "three nodes elect a leader");
        var leader = kit.Leaders.Single();
        var term = leader.Term;
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.CommitIndex >= 1), TimeSpan.FromSeconds(5), "the no-op commits");

        storages[leader.Id].Block();
        leader.Post(new Propose(LogEntryKind.Command, CommandPayload(1, 2, 3))).Should().BeTrue();
        await kit.RunForAsync(Timing.ElectionTimeoutMax * 3);

        kit.Nodes.Should().AllSatisfy(n =>
        {
            n.Term.Should().Be(term, "followers keep hearing from the leader, so nobody starts an election");
            n.LeaderId.Should().Be(leader.Id);
        });
        leader.IsLeader.Should().BeTrue("CheckQuorum still sees the followers' answers");
        kit.Nodes.Should().AllSatisfy(
            n => n.CommitIndex.Should().Be(2),
            "the entry commits on the followers' stored copies while the leader's own write is blocked");

        storages[leader.Id].Release();
        await kit.RunForAsync(Timing.HeartbeatInterval * 2);
        (await storages[leader.Id].LoadAsync(TestContext.Current.CancellationToken)).LastLogIndex.Should().Be(2);
    }

    [Fact]
    public async Task Failed_storage_write_stops_the_node()
    {
        await using var kit = new NodeTestKit();
        var storage = new GatedStorage { FailWith = new IOException("disk gone") };
        var node = await kit.StartAsync(A, ThreeVoters, storage);
        var candidate = await kit.StartPeerAsync(B);

        await candidate.SendAsync(A, 1, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), Incarnation);
        await NodeTestKit.EventuallyAsync(() => node.Completion.IsCompleted, "the loop stops on a failed write");

        node.Completion.IsFaulted.Should().BeTrue();
        node.Completion.Exception!.InnerException.Should().BeOfType<InvalidOperationException>()
            .Which.InnerException.Should().BeOfType<IOException>();
        candidate.Received.Should().BeEmpty("the vote was never stored");
        node.Role.Should().Be(RaftRole.Follower);
        node.LeaderId.Should().BeNull("a stopped node must not report a leader");
        node.Post(Tick.Instance).Should().BeFalse("a stopped node takes no more inputs");
    }

    [Fact]
    public async Task Leader_whose_write_fails_stops_reporting_leadership_and_leaves_the_transport()
    {
        await using var kit = new NodeTestKit();
        var transport = new InMemoryTransport(kit.Hub);
        var node = (RaftNode)await new RaftNodeBuilder(NodeTestKit.Cluster)
            .WithNodeId(A)
            .WithBootstrap(BootstrapMode.Single)
            .UseStateMachine(new KeyValueStateMachine())
            .UseTransport(transport)
            .UseStorage(new GatedStorage { FailWith = new IOException("disk gone") })
            .UseTimeProvider(kit.Time)
            .StartAsync(TestContext.Current.CancellationToken);
        await using var _ = node;
        kit.Nodes.Add(node);

        await kit.RunUntilAsync(() => node.Completion.IsCompleted, TimeSpan.FromSeconds(10), "the single voter elects itself, then its term write fails");

        node.IsLeader.Should().BeFalse("a stopped node must not report itself as leader");
        node.LeaderId.Should().BeNull();
        transport.State.Should().Be(TransportState.Faulted, "the stopped node leaves the transport");
    }

    [Fact]
    public async Task Single_bootstrap_elects_itself()
    {
        await using var kit = new NodeTestKit();
        var node = (RaftNode)await new RaftNodeBuilder(NodeTestKit.Cluster)
            .WithNodeId(A)
            .WithBootstrap(BootstrapMode.Single)
            .UseStateMachine(new KeyValueStateMachine())
            .UseTransport(new InMemoryTransport(kit.Hub))
            .UseTimeProvider(kit.Time)
            .StartAsync(TestContext.Current.CancellationToken);
        await using var _ = node;
        kit.Nodes.Add(node);

        node.Id.Should().Be(A);
        node.Configuration.Voters.Should().Equal(node.Id);

        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, TimeSpan.FromSeconds(10), "a single voter elects itself and commits its no-op");
        node.LeaderId.Should().Be(node.Id);
    }

    private static bool FollowersAgree(NodeTestKit kit)
    {
        var leader = kit.Leaders.Single();
        return kit.Nodes.All(n => n.LeaderId == leader.Id && n.Term == leader.Term);
    }
}
