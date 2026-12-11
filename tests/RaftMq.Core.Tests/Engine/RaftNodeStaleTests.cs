using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Stale member removal on running nodes: killed members are demoted and removed until the cluster
/// is down to <c>MinVoters</c>, and below that the leader keeps them and reports itself degraded.
/// </summary>
public sealed class RaftNodeStaleTests
{
    private static readonly RaftTimingOptions ShortStale = RaftTimingOptions.Default with { StaleNodeTimeout = TimeSpan.FromSeconds(5) };

    [Fact]
    public async Task Killed_members_are_removed_down_to_the_floor_and_then_kept()
    {
        await using var kit = new NodeTestKit();
        foreach (var (id, i) in new[] { A, B, C, D, E }.Select((id, i) => (id, i)))
        {
            await kit.StartAsync(id, Five(), seed: 60 + i, configure: b => b.WithTiming(ShortStale));
        }

        await kit.RunUntilAsync(() => kit.Leaders.Count() == 1, TimeSpan.FromSeconds(30), "five nodes elect a leader");
        var leader = kit.Leaders.Single();
        var followers = kit.Nodes.Where(n => n != leader).ToList();
        await kit.StopAsync(followers[0]);
        await kit.StopAsync(followers[1]);

        var expected = new ClusterConfiguration(
            kit.Nodes.Select(n => n.Id),
            [],
            [followers[0].Id, followers[1].Id]);
        await kit.RunUntilAsync(
            () => kit.Nodes.All(n => n.Configuration.Equals(expected)),
            TimeSpan.FromSeconds(60),
            "the leader demotes, then removes, both killed members");
        leader.GetStatus().IsDegraded.Should().BeFalse();

        await kit.StopAsync(followers[2]);
        await kit.RunUntilAsync(() => leader.GetStatus().IsDegraded, TimeSpan.FromSeconds(30), "the third voter is stale but kept");
        await kit.RunForAsync(TimeSpan.FromSeconds(20));

        leader.IsLeader.Should().BeTrue();
        leader.Configuration.Should().Be(expected, "demoting would take the cluster below MinVoters");
        leader.GetStatus().IsDegraded.Should().BeTrue();
    }
}
