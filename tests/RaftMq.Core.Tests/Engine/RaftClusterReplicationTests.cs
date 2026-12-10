using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Log replication across a few state machines: logs converge and commit, followers that were cut
/// off catch up, and a deposed leader's uncommitted entries are replaced.
/// </summary>
public sealed class RaftClusterReplicationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Proposals_on_the_leader_are_replicated_and_committed_everywhere(int seed)
    {
        var cluster = new StateMachineCluster(Five(), seed);
        var leader = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));

        for (byte i = 0; i < 20; i++)
        {
            cluster.Propose(leader, [i]);
        }

        cluster.RunFor(Timing.HeartbeatInterval * 2);

        AssertConverged(cluster, leader);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Follower_that_was_cut_off_catches_up(int seed)
    {
        var cluster = new StateMachineCluster(ThreeVoters, seed);
        var leader = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));
        var away = cluster.Nodes.First(n => n != leader);

        cluster.Isolate(away.Self);
        for (byte i = 0; i < 10; i++)
        {
            cluster.Propose(leader, [i]);
        }

        cluster.RunFor(Timing.HeartbeatInterval);
        leader.CommitIndex.Should().Be(leader.Log.LastIndex, "the other follower makes a majority");
        away.Log.LastIndex.Should().BeLessThan(leader.Log.LastIndex);

        cluster.Heal();
        cluster.RunFor(Timing.HeartbeatInterval * 4);

        AssertConverged(cluster, leader);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Deposed_leader_replaces_its_uncommitted_entries(int seed)
    {
        var cluster = new StateMachineCluster(ThreeVoters, seed);
        var old = cluster.RunUntilLeader(TimeSpan.FromSeconds(30));
        cluster.RunFor(Timing.HeartbeatInterval);
        var committed = old.CommitIndex;

        cluster.Isolate(old.Self);
        cluster.Propose(old, [0xAA]);
        cluster.Propose(old, [0xBB]);
        old.CommitIndex.Should().Be(committed, "a leader without a majority cannot commit");

        var successor = cluster.RunUntilLeader(TimeSpan.FromSeconds(30), except: old);
        cluster.Propose(successor, [0xCC]);
        cluster.RunFor(Timing.HeartbeatInterval);

        cluster.Heal();
        cluster.RunFor(Timing.ElectionTimeoutMax * 2);

        var leader = cluster.Leaders.Should().ContainSingle().Which;
        AssertConverged(cluster, leader);
        Enumerable.Range(1, (int)leader.Log.LastIndex)
            .Select(i => leader.Log[i].Payload.ToArray())
            .Should().NotContain(p => p.Length == 1 && (p[0] == 0xAA || p[0] == 0xBB));
    }

    private static void AssertConverged(StateMachineCluster cluster, RaftStateMachine leader)
    {
        var last = leader.Log.LastIndex;
        leader.CommitIndex.Should().Be(last);
        cluster.Nodes.Should().AllSatisfy(n =>
        {
            n.Log.LastIndex.Should().Be(last);
            n.CommitIndex.Should().Be(last);
            for (var i = 1L; i <= last; i++)
            {
                n.Log[i].Should().BeSameAs(leader.Log[i]);
            }
        });
    }
}
