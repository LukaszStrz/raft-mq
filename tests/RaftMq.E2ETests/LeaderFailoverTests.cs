using System.Diagnostics;
using System.Globalization;

namespace RaftMq.E2ETests;

/// <summary>
/// Spec Success Criterion 2: killing the leader produces a new leader within 3 s (median over 20
/// runs), and no acknowledged write is lost.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2EGroup.Name)]
public sealed class LeaderFailoverTests(RabbitMqBroker broker) : E2ETestBase(broker)
{
    /// <summary>Runs, 20 by default; <c>RAFTMQ_E2E_RUNS</c> changes it for a quicker local check.</summary>
    private static int Runs =>
        Environment.GetEnvironmentVariable("RAFTMQ_E2E_RUNS") is { Length: > 0 } runs
            ? int.Parse(runs, CultureInfo.InvariantCulture)
            : 20;

    [Fact]
    public async Task Killing_the_leader_elects_a_new_one_within_3_seconds_median_and_loses_no_acknowledged_write()
    {
        var times = new List<TimeSpan>();
        for (var run = 1; run <= Runs; run++)
        {
            times.Add(await KillLeaderOnceAsync(run));
        }

        var sorted = times.Order().ToList();
        var median = sorted.Count % 2 == 1
            ? sorted[sorted.Count / 2]
            : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"New leader after a leader kill, {times.Count} runs: median {median.TotalMilliseconds:F0} ms, " +
            $"min {sorted[0].TotalMilliseconds:F0} ms, max {sorted[^1].TotalMilliseconds:F0} ms " +
            $"({string.Join(", ", times.Select(static t => t.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)))}).");
        median.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    private async Task<TimeSpan> KillLeaderOnceAsync(int run)
    {
        await using var cluster = NewCluster($"kill{run}");
        await cluster.StartAsync(3);
        var (leader, _) = await cluster.WaitForFormedAsync(TimeSpan.FromSeconds(30));

        await using var load = WriteLoad.Start(cluster);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        var stopwatch = Stopwatch.StartNew();
        cluster.Node(leader.Id).Kill();
        var (next, _) = await cluster.WaitForAsync("a new leader that both survivors follow", TimeSpan.FromSeconds(30), async () =>
        {
            var agreed = await cluster.TryGetAgreedLeaderAsync();
            return agreed is not null && agreed.Id != leader.Id ? agreed : null;
        });
        var elapsed = stopwatch.Elapsed;
        cluster.Log($"Run {run}: leader {leader.Id[..8]} (term {leader.Term}) killed, {next.Id[..8]} leads term {next.Term} after {elapsed.TotalMilliseconds:F0} ms.");

        // Keep writing under the new leader for a moment, then check nothing acknowledged was lost.
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        await load.StopAsync();
        await load.VerifyAsync(TimeSpan.FromSeconds(10));
        return elapsed;
    }
}
