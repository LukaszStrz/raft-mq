using System.Diagnostics;

namespace RaftMq.E2ETests;

/// <summary>Spec Success Criterion 1: three nodes form a cluster with no peer configuration.</summary>
[Trait("Category", "E2E")]
[Collection(E2EGroup.Name)]
public sealed class ClusterFormationTests(RabbitMqBroker broker) : E2ETestBase(broker)
{
    [Fact]
    public async Task Three_nodes_form_a_cluster_and_elect_a_leader_within_5_seconds_of_the_last_one_starting()
    {
        await using var cluster = NewCluster("form");

        // Started one after another. The clock starts when the last process is launched, so it
        // includes that process's own start-up.
        await cluster.StartAsync(1);
        await cluster.StartAsync(1);
        var stopwatch = Stopwatch.StartNew();
        await cluster.StartAsync(1);
        var running = stopwatch.Elapsed;
        var (leader, _) = await cluster.WaitForFormedAsync(TimeSpan.FromSeconds(30));
        var elapsed = stopwatch.Elapsed;

        cluster.Log($"Leader {leader.Id[..8]} of {leader.Voters.Length} voters, term {leader.Term}: {elapsed.TotalMilliseconds:F0} ms after the last node was launched (its endpoint answered after {running.TotalMilliseconds:F0} ms).");
        leader.Voters.Should().HaveCount(3);
        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        await using var load = WriteLoad.Start(cluster);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        await load.StopAsync();
        await load.VerifyAsync(TimeSpan.FromSeconds(10));
    }
}
