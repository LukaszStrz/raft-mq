using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Nodes that start with no configuration form the cluster with the <c>ExpectInitialMembers(n)</c>
/// handshake over the InMemory transport, join a cluster that already exists, or give up their
/// identity when the set they locked does not form.
/// </summary>
public sealed class RaftNodeBootstrapTests
{
    private static readonly string Incarnation = RaftNode.IncarnationOf(ThreeVoters);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NodeId Numbered(char prefix, int i) =>
        NodeId.Parse(prefix + i.ToString("x31", System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Three_nodes_form_one_cluster_elect_a_leader_and_commit(int seed)
    {
        await using var kit = new NodeTestKit();
        var storages = new Dictionary<NodeId, GatedStorage>();
        foreach (var (id, i) in new[] { C, A, B }.Select((id, i) => (id, i)))
        {
            storages[id] = new GatedStorage();
            await kit.StartAsync(id, null, storages[id], seed: (seed * 10) + i);
        }

        kit.Nodes.Should().AllSatisfy(n => n.IsBootstrapping.Should().BeTrue());

        await kit.RunUntilAsync(() => kit.Nodes.All(n => !n.IsBootstrapping), Limit, "the three nodes commit their set");
        kit.Nodes.Should().AllSatisfy(n => n.Configuration.Should().Be(ThreeVoters));
        foreach (var (id, storage) in storages)
        {
            var state = await storage.LoadAsync(Ct);
            state.BootstrapLock.Should().Equal(A, B, C);
            state.Configuration!.Incarnation.Should().Be(Incarnation, "node {0} stored its incarnation", id);
            state.Configuration.Configuration.Should().Be(ThreeVoters);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, Limit, "the cluster elects a leader");
        var leader = kit.Leaders.Single();
        var result = leader.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await kit.RunUntilAsync(() => result.IsCompleted && kit.Nodes.All(n => n.AppliedIndex == leader.CommitIndex), Limit, "the command commits everywhere");
        await result;

        kit.Nodes.Should().AllSatisfy(n => n.DiscoveredNodes.Should().AllSatisfy(d => d.Incarnation.Should().Be(Incarnation)));
    }

    [Fact]
    public async Task A_node_outside_the_initial_set_joins_the_existing_cluster_and_is_promoted()
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in new[] { A, B, C, D }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, null, seed: i + 1);
        }

        // Which three form the set depends on who heard whom first: the node that started first may
        // have announced itself before the others listened. The fourth joins whichever set formed.
        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1 && kit.Nodes.All(n => !n.IsBootstrapping), Limit, "three nodes form the cluster and the fourth joins it");
        var voters = kit.Leaders.Single().Configuration.Voters;
        voters.Should().HaveCount(3);
        var late = kit.Nodes.Single(n => !voters.Contains(n.Id));

        // The leader adds the joined node as a learner and promotes it once it caught up from index 1.
        await kit.RunUntilAsync(() => kit.Nodes.All(n => n.Configuration.IsVoter(late.Id)), Limit, "the joined node is promoted");
        var leader = kit.Leaders.Single();
        await kit.RunUntilAsync(() => late.AppliedIndex == leader.CommitIndex, Limit, "the new voter applies the log from its start");
    }

    [Fact]
    public async Task A_node_that_starts_after_the_cluster_formed_joins_it()
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in new[] { B, C, D }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, null, seed: i + 1);
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, Limit, "B, C and D form the cluster");

        // A has the lowest id, but a node that hears a leader joins instead of bootstrapping.
        var late = await kit.StartAsync(A, null, seed: 9);
        await kit.RunUntilAsync(() => !late.IsBootstrapping, Limit, "A joins the existing cluster");

        late.Configuration.Voters.Should().Equal(B, C, D);
        kit.Nodes.Where(n => n.Id != A).Should().AllSatisfy(n => n.Configuration.Voters.Should().Equal(B, C, D));
    }

    /// <summary>
    /// Three new nodes, whose ids sort before the existing members', start together beside a
    /// cluster that holds data, at several points of its leader's heartbeat cycle, either while the
    /// leader runs or just after it crashed (the others need an election to replace it). They must
    /// join that cluster instead of forming a rival of the same name, which would be permanent.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 500)]
    [InlineData(true, 0)]
    [InlineData(true, 300)]
    [InlineData(true, 600)]
    [InlineData(true, 900)]
    public async Task New_nodes_started_together_join_an_existing_cluster_instead_of_forming_a_rival(bool killLeader, int offsetMs)
    {
        await using var kit = new NodeTestKit();
        var existing = Enumerable.Range(1, killLeader ? 4 : 3).Select(i => Numbered('5', i)).ToArray();
        var newcomers = Enumerable.Range(1, 3).Select(i => Numbered('1', i)).ToArray();
        var seed = 1;
        foreach (var id in existing)
        {
            await kit.StartAsync(id, null, seed: seed++, configure: b => b.WithBootstrap(BootstrapMode.ExpectInitialMembers(existing.Length)));
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1 && kit.Nodes.All(n => !n.IsBootstrapping), Limit, "the existing cluster forms");
        var write = kit.Leaders.Single().ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), Ct);
        await kit.RunUntilAsync(() => write.IsCompleted, Limit, "the existing cluster holds data");
        await write;
        await kit.RunForAsync(TimeSpan.FromSeconds(3) + TimeSpan.FromMilliseconds(offsetMs));
        var incarnation = BootstrapHandshake.IncarnationOf(existing);
        if (killLeader)
        {
            await kit.StopAsync(kit.Leaders.Single());
        }

        var started = new List<RaftNode>();
        foreach (var id in newcomers)
        {
            started.Add(await kit.StartAsync(id, null, seed: seed++));
        }

        await kit.RunUntilAsync(() => started.All(n => !n.IsBootstrapping), Limit + Limit, "the new nodes leave the handshake");
        started.Should().AllSatisfy(n =>
        {
            n.IsRemoved.Should().BeFalse();
            n.Configuration.Voters.Should().BeSubsetOf(existing, "node {0} joined the existing cluster", n.Id);
        });

        // Let any split detection run: nobody may see a second cluster of the same name.
        await kit.RunForAsync(TimeSpan.FromSeconds(10));
        kit.Nodes.Should().AllSatisfy(n =>
        {
            n.GetStatus().SplitBootstrapIncarnations.Should().BeEmpty();
            n.DiscoveredNodes.Should().AllSatisfy(d => d.Incarnation.Should().Be(incarnation));
        });
    }

    [Fact]
    public async Task A_node_whose_locked_set_does_not_form_wipes_its_storage_and_stops()
    {
        await using var kit = new NodeTestKit();
        var storage = new GatedStorage();
        var a = await kit.StartAsync(A, null, storage, seed: 1);
        var b = await kit.StartAsync(B, null, seed: 2);

        // C proposes A, B, C but never locks it.
        var c = await kit.StartPeerAsync(C);
        var proposal = new Heartbeat(false, [A, B, C], [], []);
        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromSeconds(5); elapsed += TimeSpan.FromSeconds(1))
        {
            await c.BroadcastAsync(0, proposal, string.Empty);
            await kit.RunForAsync(TimeSpan.FromSeconds(1));
        }

        (await storage.LoadAsync(Ct)).BootstrapLock.Should().Equal(A, B, C);
        c.ReceivedBodies<BootstrapLock>().Should().Contain(l => l.Set.SetEquals(new[] { A, B, C }));
        c.Discovery.Where(e => e.From == A).Select(e => e.Body).OfType<Heartbeat>().Last().LockedSet.Should().Equal(A, B, C);

        await kit.RunUntilAsync(() => a.IsAbandoned && b.IsAbandoned, Limit + TimeSpan.FromSeconds(5), "the lock times out");

        var wiped = await storage.LoadAsync(Ct);
        wiped.BootstrapLock.Should().BeNull("the node wiped its storage");
        wiped.Configuration.Should().BeNull();
        var propose = () => a.ProposeAsync(new byte[1], Ct);
        await propose.Should().ThrowAsync<InvalidOperationException>().WithMessage("*bootstrap*new id*");
    }

    [Fact]
    public async Task A_node_that_has_not_locked_waits_as_long_as_it_takes()
    {
        await using var kit = new NodeTestKit();
        var a = await kit.StartAsync(A, null, seed: 1);
        await kit.RunForAsync(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(500));
        a.IsBootstrapping.Should().BeTrue();

        // The other two start a minute later.
        await kit.StartAsync(B, null, seed: 2);
        await kit.StartAsync(C, null, seed: 3);

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, Limit, "the cluster forms once three nodes are up");
        a.IsAbandoned.Should().BeFalse();
    }

    [Fact]
    public async Task A_discovering_node_ignores_raft_messages()
    {
        await using var kit = new NodeTestKit();
        await kit.StartAsync(A, null, seed: 1);
        var peer = await kit.StartPeerAsync(B);

        await peer.SendAsync(A, 5, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), Incarnation);
        await peer.SendAsync(A, 5, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), string.Empty);
        await kit.RunForAsync(TimeSpan.FromMilliseconds(200));

        peer.ReceivedBodies<RequestVoteResult>().Should().BeEmpty();
        kit.Nodes.Single().Term.Should().Be(0);
    }

    [Fact]
    public async Task A_node_drops_raft_messages_of_another_incarnation()
    {
        await using var kit = new NodeTestKit();
        var a = await kit.StartAsync(A, ThreeVoters, seed: 1);
        var peer = await kit.StartPeerAsync(B);

        await peer.SendAsync(A, 5, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), "other");
        await kit.RunForAsync(TimeSpan.FromMilliseconds(200));
        peer.ReceivedBodies<RequestVoteResult>().Should().BeEmpty();
        a.Term.Should().Be(0);

        await peer.SendAsync(A, 5, new RequestVote(0, 0, PreVote: false, LeadershipTransfer: false), Incarnation);
        await kit.RunForAsync(TimeSpan.FromMilliseconds(200));
        peer.ReceivedBodies<RequestVoteResult>().Should().ContainSingle().Which.VoteGranted.Should().BeTrue();
    }

    [Fact]
    public async Task Heartbeats_carry_the_proposal_while_discovering_and_the_incarnation_set_after()
    {
        await using var kit = new NodeTestKit();
        var peer = await kit.StartPeerAsync(L);
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, null, seed: i + 1);
        }

        await kit.RunForAsync(TimeSpan.FromSeconds(1));
        peer.Discovery.Select(e => e.Body).OfType<Heartbeat>().Should().Contain(h => h.ProposedSet.SetEquals(new[] { A, B, C }));

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, Limit, "the cluster forms");
        await kit.RunForAsync(TimeSpan.FromSeconds(2));
        var last = peer.Discovery.Where(e => e.From == kit.Leaders.Single().Id).Last();
        last.Incarnation.Should().Be(Incarnation);
        var heartbeat = last.Body.Should().BeOfType<Heartbeat>().Subject;
        heartbeat.IsLeader.Should().BeTrue();
        heartbeat.ProposedSet.Should().BeEmpty();
        heartbeat.LockedSet.Should().Equal(A, B, C);
        heartbeat.IncarnationSet.Should().Equal(A, B, C);
    }

    [Fact]
    public async Task Single_mode_is_unchanged_and_the_static_hook_still_works()
    {
        await using var kit = new NodeTestKit();
        var single = await kit.StartAsync(A, null, configure: b => b.WithBootstrap(BootstrapMode.Single));

        single.IsBootstrapping.Should().BeFalse();
        await kit.RunUntilAsync(() => single.IsLeader, Limit, "a single node elects itself");
    }

    [Fact]
    public async Task Bootstrapping_raises_membership_changed()
    {
        await using var kit = new NodeTestKit();
        var changes = new List<MembershipChangedEventArgs>();
        foreach (var (id, i) in new[] { A, B, C }.Select((id, i) => (id, i)))
        {
            var node = await kit.StartAsync(id, null, seed: i + 1);
            if (id == A)
            {
                node.MembershipChanged += (_, e) =>
                {
                    lock (changes)
                    {
                        changes.Add(e);
                    }
                };
            }
        }

        await kit.RunUntilAsync(() => kit.Nodes.All(n => !n.IsBootstrapping), Limit, "the cluster forms");
        await NodeTestKit.EventuallyAsync(() => { lock (changes) { return changes.Count > 0; } }, "the event is raised");

        changes[0].PreviousConfiguration.Should().Be(ClusterConfiguration.Empty);
        changes[0].Configuration.Should().Be(ThreeVoters);
    }
}
