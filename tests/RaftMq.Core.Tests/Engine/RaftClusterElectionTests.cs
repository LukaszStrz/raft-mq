using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// PreVote and CheckQuorum across a few state machines: the acceptance criteria of T09.
/// </summary>
public sealed class RaftClusterElectionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Healthy_leader_keeps_its_leadership_and_term(int seed)
    {
        var cluster = new StateMachineCluster(Five(), seed);
        var leader = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));
        var term = leader.CurrentTerm;

        cluster.RunFor(Timing.ElectionTimeoutMax * 20);

        cluster.Leaders.Should().ContainSingle().Which.Should().BeSameAs(leader);
        cluster.Nodes.Should().AllSatisfy(n => n.Status.Should().Be(
            new RaftStatus(n == leader ? RaftRole.Leader : RaftRole.Follower, term, leader.Self)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Rejoining_partitioned_node_does_not_raise_the_cluster_term(int seed)
    {
        var cluster = new StateMachineCluster(ThreeVoters, seed);
        var leader = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));
        var term = leader.CurrentTerm;
        var away = cluster.Nodes.First(n => n != leader);

        cluster.Isolate(away.Self);
        cluster.RunFor(Timing.ElectionTimeoutMax * 10);

        away.CurrentTerm.Should().Be(term, "an isolated node only runs PreVotes, which never raise its term");
        leader.Status.Should().Be(new RaftStatus(RaftRole.Leader, term, leader.Self));

        cluster.Heal();
        cluster.RunFor(Timing.ElectionTimeoutMax);

        cluster.Nodes.Should().AllSatisfy(n => n.CurrentTerm.Should().Be(term));
        cluster.Leaders.Should().ContainSingle().Which.Should().BeSameAs(leader);
        away.Status.Should().Be(new RaftStatus(RaftRole.Follower, term, leader.Self));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Minority_leader_steps_down_within_one_election_timeout(int seed)
    {
        var cluster = new StateMachineCluster(Five(), seed);
        var leader = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));
        var term = leader.CurrentTerm;
        cluster.RunFor(Timing.HeartbeatInterval * 2);

        cluster.Isolate(leader.Self);
        var isolatedAt = cluster.Now;
        while (leader.Role == RaftRole.Leader)
        {
            cluster.RunFor(cluster.Step);
        }

        (cluster.Now - isolatedAt).Should().BeLessThanOrEqualTo(Timing.ElectionTimeoutMin + cluster.Step);
        leader.Status.Should().Be(new RaftStatus(RaftRole.Follower, term, null));

        cluster.RunFor(Timing.ElectionTimeoutMax * 3);
        var newLeader = cluster.Leaders.Should().ContainSingle().Which;
        newLeader.Should().NotBeSameAs(leader);

        cluster.Heal();
        cluster.RunFor(Timing.ElectionTimeoutMax);

        cluster.Leaders.Should().ContainSingle().Which.Should().BeSameAs(newLeader);
        leader.Status.Should().Be(new RaftStatus(RaftRole.Follower, newLeader.CurrentTerm, newLeader.Self));
    }
}
