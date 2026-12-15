namespace RaftMq.Tests.Simulation;

/// <summary>
/// Runs the deterministic bootstrap simulation over the same seeds as <see cref="SimulationTests"/>:
/// concurrent starts of <c>n</c>, <c>n + 1</c> and <c>2n</c> nodes, and of <c>n</c> new nodes beside a
/// cluster that is electing a leader, under loss, reordering, partitions
/// and crashes must never commit two sets that share a node, and must eventually give every node a
/// configuration.
/// </summary>
public sealed class BootstrapSimulationTests
{
    [Theory]
    [MemberData(nameof(SimulationTests.Seeds), MemberType = typeof(SimulationTests))]
    public void Every_invariant_holds(int seed)
    {
        using var simulation = new BootstrapSimulation(new BootstrapSimulationOptions(seed));
        var summary = simulation.Run();
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    [Fact]
    public void The_seeds_cover_every_scenario_and_abandoned_identities()
    {
        var scenarios = new HashSet<string>();
        var abandoned = false;
        var joined = false;
        for (var seed = 1; seed <= 30; seed++)
        {
            using var simulation = new BootstrapSimulation(new BootstrapSimulationOptions(seed));
            var summary = simulation.Run();
            scenarios.Add(simulation.Scenario);
            abandoned |= !summary.Contains(", 0 identities abandoned", StringComparison.Ordinal);
            joined |= !summary.Contains(", 0 joins", StringComparison.Ordinal);
        }

        scenarios.Should().BeEquivalentTo(["n", "n + 1", "2n", "burst"]);
        joined.Should().BeTrue("nodes outside the first set join it");
        abandoned.Should().BeTrue("crashes and loss leave some locked sets that never form");
    }

    [Fact]
    public void The_same_seed_replays_the_same_run()
    {
        static string[] RunOnce()
        {
            using var simulation = new BootstrapSimulation(new BootstrapSimulationOptions(7));
            return [simulation.Run(), .. simulation.RecentEvents];
        }

        var first = RunOnce();
        RunOnce().Should().Equal(first);
    }
}
