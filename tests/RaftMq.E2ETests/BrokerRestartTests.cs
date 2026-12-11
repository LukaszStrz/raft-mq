using System.Diagnostics;

namespace RaftMq.E2ETests;

/// <summary>
/// The nodes outlive a RabbitMQ restart: they reconnect, the cluster has a leader of the same voters
/// again, writes go through every node, and nothing acknowledged before the outage is lost.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2EGroup.Name)]
public sealed class BrokerRestartTests(RabbitMqBroker broker) : E2ETestBase(broker)
{
    [Fact]
    public async Task The_cluster_recovers_after_a_broker_restart_without_losing_an_acknowledged_write()
    {
        await using var cluster = NewCluster("restart");
        await cluster.StartAsync(3);
        var (before, _) = await cluster.WaitForFormedAsync(TimeSpan.FromSeconds(30));
        await using var load = WriteLoad.Start(cluster);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);

        var stopwatch = Stopwatch.StartNew();
        await Broker.RestartAsync(downtime: TimeSpan.FromSeconds(5));
        var restarted = stopwatch.Elapsed;

        // Recovered once the nodes agree on a leader of the same three voters and a write through
        // each node is acknowledged.
        var (after, _) = await cluster.WaitForAsync("a leader of the same voters after the restart", TimeSpan.FromSeconds(60), async () =>
            await cluster.TryGetAgreedLeaderAsync() is { } leader && leader.Voters.Order(StringComparer.Ordinal).SequenceEqual(before.Voters.Order(StringComparer.Ordinal))
                ? leader
                : null);
        foreach (var node in cluster.Running)
        {
            await cluster.WaitForAsync($"a write through {node.Name}", TimeSpan.FromSeconds(30), async () =>
                await load.WriteAsync(node) ? node : null);
        }

        cluster.Log(
            $"Broker back after {restarted.TotalMilliseconds:F0} ms; cluster recovered after {stopwatch.Elapsed.TotalMilliseconds:F0} ms " +
            $"(leader {after.Id[..8]} term {after.Term}, was {before.Id[..8]} term {before.Term}).");
        cluster.Running.Should().HaveCount(3, "no node may stop because of the outage");

        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        await load.StopAsync();
        await load.VerifyAsync(TimeSpan.FromSeconds(10));
    }
}
