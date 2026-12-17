using System.Globalization;
using RaftMq.Engine;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// Runs the deterministic simulation over a list of seeds, and proves the harness catches broken rules.
/// </summary>
/// <remarks>
/// CI runs seeds 1 to 100; the nightly simulation workflow sets <c>RAFTMQ_SEEDS</c>. Locally, <c>RAFTMQ_SEED=n</c> replays one seed, and
/// <c>RAFTMQ_SEEDS=count</c> runs that many random seeds instead; a failure names its seed.
/// Turn every seed that found a bug into a fixed-seed regression test.
/// </remarks>
public sealed class SimulationTests
{
    public const int CiSeedCount = 100;

    public static TheoryData<int> Seeds()
    {
        if (Environment.GetEnvironmentVariable("RAFTMQ_SEED") is { Length: > 0 } seed)
        {
            return [int.Parse(seed, CultureInfo.InvariantCulture)];
        }

        if (Environment.GetEnvironmentVariable("RAFTMQ_SEEDS") is { Length: > 0 } count)
        {
            return [.. Enumerable.Range(0, int.Parse(count, CultureInfo.InvariantCulture)).Select(_ => Random.Shared.Next())];
        }

        return [.. Enumerable.Range(1, CiSeedCount)];
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Every_invariant_holds(int seed)
    {
        using var simulation = new Simulation(new SimulationOptions(seed));
        var summary = simulation.Run();
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    /// <summary>
    /// Random seeds that found a bug, replayed on every run.
    /// </summary>
    [Theory]
    [InlineData(710450495)] // Two leaving voters handed leadership back and forth, so neither was ever removed.
    public void Seeds_that_found_bugs_hold_every_invariant(int seed)
    {
        using var simulation = new Simulation(new SimulationOptions(seed));
        var summary = simulation.Run();
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    [Fact]
    public void Nodes_far_behind_catch_up_by_snapshot()
    {
        // Crashed and cut-off nodes fall behind leaders that compact every few entries, so they
        // can only catch up by installing the leader's snapshot, sent in chunks.
        var installed = 0;
        for (var seed = 1; seed <= 10; seed++)
        {
            using var simulation = new Simulation(new SimulationOptions(seed));
            simulation.Run();
            simulation.Checker.SnapshotsTaken.Should().BePositive();
            installed += simulation.Checker.SnapshotsInstalled;
        }

        installed.Should().BePositive();
    }

    [Fact]
    public void Fourth_and_fifth_nodes_become_voters_without_configuration()
    {
        // Three voters and two nodes outside the configuration: leaders hear the two on the control
        // channel, add them as learners and promote them, through crashes, partitions and changes.
        for (var seed = 1; seed <= 10; seed++)
        {
            using var simulation = new Simulation(new SimulationOptions(seed) { NodeCount = 3, SpareNodes = 2 });
            simulation.Run();

            var leader = simulation.Nodes.Single(n => n.Machine!.Role == RaftRole.Leader);
            leader.Machine!.CommittedConfiguration.Voters.Should().HaveCount(5)
                .And.BeEquivalentTo(simulation.Nodes.Select(n => n.Id));
        }
    }

    [Fact]
    public void Leaving_leaders_hand_over_and_are_removed_while_the_cluster_keeps_serving()
    {
        // Every run ends by checking that the cluster commits and applies again (liveness), and
        // leaving nodes come back under new ids, so leaves never wear the cluster down.
        var leaderLeaves = 0;
        var handovers = 0;
        for (var seed = 1; seed <= 10; seed++)
        {
            using var simulation = new Simulation(new SimulationOptions(seed));
            simulation.Run();
            leaderLeaves += simulation.LeaderLeavesDone;
            handovers += simulation.LeaderHandovers;
        }

        leaderLeaves.Should().BePositive();
        handovers.Should().BePositive("a leaving leader hands leadership over first");
    }

    [Fact]
    public void The_same_seed_replays_the_same_run()
    {
        static string[] RunOnce()
        {
            using var simulation = new Simulation(new SimulationOptions(7));
            return [simulation.Run(), .. simulation.RecentEvents];
        }

        var first = RunOnce();
        first.Should().HaveCountGreaterThan(50, "the trace holds the elections, crashes and partitions of the run");
        RunOnce().Should().Equal(first);
    }

    [Theory]
    [InlineData(BrokenRule.SkipDurabilityBarrier)]
    [InlineData(BrokenRule.DiskLostOnRestart)]
    [InlineData(BrokenRule.StaleReads)]
    [InlineData(BrokenRule.NoDeduplication)]
    public void A_broken_rule_is_caught(BrokenRule rule)
    {
        SimulationFailure? caught = null;
        for (var seed = 1; seed <= 20 && caught is null; seed++)
        {
            using var simulation = new Simulation(new SimulationOptions(seed) { BrokenRule = rule });
            try
            {
                simulation.Run();
            }
            catch (SimulationFailure failure)
            {
                caught = failure;
            }
        }

        caught.Should().NotBeNull("a broken {0} must fail a run within 20 seeds", rule);
        caught!.Invariant.Should().NotBe(InvariantChecker.Liveness, "a safety invariant must catch it");
        caught.Message.Should().Contain($"RAFTMQ_SEED={caught.Seed}");
    }
}
