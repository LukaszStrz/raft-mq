namespace RaftMq.Tests.Simulation;

/// <summary>
/// Runs the simulation as a slow broker outage over the same seeds as <see cref="SimulationTests"/>:
/// nodes lose the broker one at a time, the leader demotes and removes them as they go stale, and
/// the cluster never shrinks below <c>MinVoters</c>. Once the broker is back, every node rejoins.
/// </summary>
public sealed class OutageSimulationTests
{
    [Theory]
    [MemberData(nameof(SimulationTests.Seeds), MemberType = typeof(SimulationTests))]
    public void Every_invariant_holds(int seed)
    {
        using var simulation = new Simulation(Outage(seed));
        var summary = simulation.Run();
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    [Fact]
    public void Stale_nodes_are_removed_during_the_outage()
    {
        // A removed node learns of its removal once the broker is back, and wipes itself.
        var wipes = 0;
        for (var seed = 1; seed <= 10; seed++)
        {
            using var simulation = new Simulation(Outage(seed));
            simulation.Run();
            wipes += simulation.Checker.Wipes;
        }

        wipes.Should().BePositive();
    }

    [Fact]
    public void Shrinking_below_the_floor_is_caught()
    {
        SimulationFailure? caught = null;
        for (var seed = 1; seed <= 20 && caught is null; seed++)
        {
            using var simulation = new Simulation(Outage(seed) with { BrokenRule = BrokenRule.NoMinVotersFloor });
            try
            {
                simulation.Run();
            }
            catch (SimulationFailure failure)
            {
                caught = failure;
            }
        }

        caught.Should().NotBeNull("leaders with no floor shrink the cluster to one voter");
        caught!.Invariant.Should().Be(InvariantChecker.MinVotersFloor);
    }

    private static SimulationOptions Outage(int seed)
    {
        var options = new SimulationOptions(seed) { SlowOutage = true, CrashesPerSecond = 0.1 };
        return options with { Timing = options.Timing with { StaleNodeTimeout = TimeSpan.FromSeconds(2) } };
    }
}
