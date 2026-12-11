namespace RaftMq.Tests.Simulation;

/// <summary>
/// Runs the deterministic simulation with a split bootstrap over the same seeds as
/// <see cref="SimulationTests"/>: two clusters of the same name formed on disjoint sets, cut off
/// from each other for a while, under the usual faults, crashes, partitions and membership changes.
/// Every split must be detected and resolved (the cluster whose set sorts last dissolves into the
/// other) or reported (it recorded the split because it holds data), and a member holding data
/// never gives up its identity, also when cut off from its own cluster after a rejected Dissolve.
/// </summary>
public sealed class SplitBootstrapSimulationTests
{
    [Theory]
    [MemberData(nameof(SimulationTests.Seeds), MemberType = typeof(SimulationTests))]
    public void Every_invariant_holds(int seed)
    {
        using var simulation = new Simulation(new SimulationOptions(seed) { SplitBootstrap = true });
        var summary = simulation.Run();
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    /// <summary>
    /// Random seeds that found a bug, replayed on every run.
    /// </summary>
    [Theory]
    [InlineData(503728580)] // A dissolve wiped most of the voters that committed an entry: a false alarm.
    [InlineData(1011402822)] // A member held an uncommitted command when its cluster dissolved without it.
    public void Seeds_that_found_bugs_hold_every_invariant(int seed)
    {
        using var simulation = new Simulation(new SimulationOptions(seed) { SplitBootstrap = true });
        var summary = simulation.Run();
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    [Fact]
    public void The_seeds_cover_dissolved_and_recorded_splits_and_members_giving_up_alone()
    {
        var dissolved = false;
        var recorded = false;
        var orphans = false;
        for (var seed = 1; seed <= 40 && !(dissolved && recorded && orphans); seed++)
        {
            using var simulation = new Simulation(new SimulationOptions(seed) { SplitBootstrap = true });
            var summary = simulation.Run();
            dissolved |= !summary.Contains(" 0 members dissolved", StringComparison.Ordinal);
            recorded |= !summary.Contains(" 0 recorded the split", StringComparison.Ordinal);
            orphans |= !summary.Contains(" 0 gave up alone", StringComparison.Ordinal);
        }

        dissolved.Should().BeTrue("clusters without commands dissolve");
        recorded.Should().BeTrue("clusters with commands record the split");
        orphans.Should().BeTrue("members that miss the committed Dissolve give up their identity on their own");
    }
}
