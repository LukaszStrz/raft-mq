using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace RaftMq.E2ETests;

/// <summary>
/// Spec Success Criterion 6: the throughput baseline, proposals/s and p99 commit latency on three
/// sample nodes over a local RabbitMQ. It has no target, so it only reports, and it is explicit: a
/// normal E2E run skips it. Run it with <c>--filter-class *ThroughputBenchmark --explicit only</c>.
/// </summary>
/// <remarks>
/// Each write is an HTTP <c>PUT /kv/{key}</c> to a sample node, which calls <c>ProposeAsync</c> and
/// answers once the command is committed and applied on that node. A write's latency is the time
/// the client waits for that answer, so it includes the loopback HTTP hop.
/// </remarks>
[Trait("Category", "E2E")]
[Trait("Category", "Benchmark")]
[Collection(E2EGroup.Name)]
public sealed class ThroughputBenchmark(RabbitMqBroker broker) : E2ETestBase(broker)
{
    /// <summary>Writes in flight at once, each step measured on its own.</summary>
    private static readonly int[] Concurrency = [1, 4, 16, 64];

    /// <summary>The size of each written value: a small command, as most state machines use.</summary>
    private const int ValueBytes = 100;

    /// <summary>Seconds each step runs, 10 by default; <c>RAFTMQ_BENCH_SECONDS</c> changes it.</summary>
    private static TimeSpan StepDuration => TimeSpan.FromSeconds(
        Environment.GetEnvironmentVariable("RAFTMQ_BENCH_SECONDS") is { Length: > 0 } seconds
            ? double.Parse(seconds, CultureInfo.InvariantCulture)
            : 10);

    [Fact(Explicit = true)]
    public async Task Measures_proposals_per_second_and_commit_latency_on_three_nodes()
    {
        await using var cluster = NewCluster("bench");
        await cluster.StartAsync(3);
        var (leaderStatus, _) = await cluster.WaitForFormedAsync(TimeSpan.FromSeconds(30));
        var leader = cluster.Node(leaderStatus.Id);
        var follower = cluster.Running.First(n => n.Id != leader.Id);
        var value = new string('v', ValueBytes);

        // Warm up: JIT, connection pools and the broker's queues.
        await RunStepAsync([leader], 16, TimeSpan.FromSeconds(2), value, "warmup");

        var results = new List<StepResult>();
        foreach (var inFlight in Concurrency)
        {
            results.Add(await RunStepAsync([leader], inFlight, StepDuration, value, $"leader-{inFlight}"));
        }

        // The same load sent to a follower, which forwards each proposal to the leader.
        results.Add(await RunStepAsync([follower], 16, StepDuration, value, "follower-16"));

        var after = await cluster.TryGetAgreedLeaderAsync();
        var report = Report(results, leaderStatus.Term == after?.Term && after.Id == leaderStatus.Id);
        cluster.Log(report);

        // No target (V1 has none): the run only has to have worked.
        results.Should().OnlyContain(static r => r.Succeeded > 0 && r.Failed == 0, "every write should be acknowledged while the leader is stable");
    }

    private static async Task<StepResult> RunStepAsync(NodeProcess[] targets, int inFlight, TimeSpan duration, string value, string name)
    {
        var latencies = new List<double>[inFlight];
        var failed = 0;
        var stopwatch = Stopwatch.StartNew();

        await Task.WhenAll(Enumerable.Range(0, inFlight).Select(worker => Task.Run(async () =>
        {
            var mine = latencies[worker] = new List<double>(4096);
            var target = targets[worker % targets.Length];
            for (var i = 0; stopwatch.Elapsed < duration; i++)
            {
                var start = Stopwatch.GetTimestamp();
                if (await target.TryPutAsync($"{name}-{worker}-{i}", value))
                {
                    mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }
            }
        })));

        var elapsed = stopwatch.Elapsed;
        var all = latencies.SelectMany(static l => l).Order().ToArray();
        return new StepResult(name, inFlight, all.Length, failed, elapsed, all);
    }

    private static string Report(List<StepResult> results, bool leaderStable)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Throughput on 3 nodes, {ValueBytes}-byte values, {StepDuration.TotalSeconds:F0} s per step, " +
            $"{Environment.ProcessorCount} cores, {RuntimeInformation.OSDescription}, .NET {Environment.Version}, " +
            $"leader stable: {leaderStable}.");
        text.AppendLine("| Target | In flight | Proposals/s | p50 ms | p90 ms | p99 ms | max ms | Failed |");
        text.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var r in results)
        {
            text.AppendLine(CultureInfo.InvariantCulture,
                $"| {(r.Name.StartsWith("leader", StringComparison.Ordinal) ? "leader" : "follower")} | {r.InFlight} | " +
                $"{r.Succeeded / r.Elapsed.TotalSeconds:F0} | {Percentile(r.Latencies, 50):F1} | {Percentile(r.Latencies, 90):F1} | " +
                $"{Percentile(r.Latencies, 99):F1} | {(r.Latencies.Length > 0 ? r.Latencies[^1] : 0):F1} | {r.Failed} |");
        }

        return text.ToString();
    }

    /// <summary>Nearest-rank percentile of sorted values.</summary>
    private static double Percentile(double[] sorted, int percent) =>
        sorted.Length == 0 ? 0 : sorted[Math.Max(0, (int)Math.Ceiling(percent / 100.0 * sorted.Length) - 1)];

    private sealed record StepResult(string Name, int InFlight, int Succeeded, int Failed, TimeSpan Elapsed, double[] Latencies);
}
