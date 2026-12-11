using System.Diagnostics;

namespace RaftMq.E2ETests;

/// <summary>
/// Spec Success Criterion 3, under steady write load: a 4th and 5th node become voters on their own,
/// a node that leaves gracefully is removed within <c>LeaveTimeout</c>, a killed node is demoted and
/// removed after <c>StaleNodeTimeout</c>, and a stale voter is kept once removing it would go below
/// <c>MinVoters</c>. No acknowledged write is lost along the way.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2EGroup.Name)]
public sealed class MembershipTests(RabbitMqBroker broker) : E2ETestBase(broker)
{
    // The sample node runs with the library defaults.
    private static readonly TimeSpan LeaveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StaleNodeTimeout = TimeSpan.FromSeconds(30);
    private const int MinVoters = 3;

    /// <summary>Slack for a timeout measured from outside: polling, heartbeats and the commit.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Nodes_join_leave_and_go_stale_under_load_without_losing_an_acknowledged_write()
    {
        await using var cluster = NewCluster("members");
        await cluster.StartAsync(3);
        await cluster.WaitForFormedAsync(TimeSpan.FromSeconds(30));
        await using var load = WriteLoad.Start(cluster);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        // A 4th and, a little later, a 5th node become voters with no configuration.
        var fourth = (await cluster.StartAsync(1))[0];
        var (_, joined) = await WaitForVoterAsync(cluster, fourth);
        cluster.Log($"4th node {fourth.Id[..8]} became a voter {joined.TotalMilliseconds:F0} ms after its endpoint answered.");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        var fifth = (await cluster.StartAsync(1))[0];
        (_, joined) = await WaitForVoterAsync(cluster, fifth);
        cluster.Log($"5th node {fifth.Id[..8]} became a voter {joined.TotalMilliseconds:F0} ms after its endpoint answered.");
        await cluster.WaitForFormedAsync(TimeSpan.FromSeconds(10));

        // A follower that leaves gracefully is removed within LeaveTimeout, and its process stops.
        var leaving = await FollowerAsync(cluster);
        var stopwatch = Stopwatch.StartNew();
        await leaving.LeaveAsync();
        await WaitUntilAsync(cluster, $"{leaving.Name} to be removed", LeaveTimeout + Slack, s => !s.IsMember(leaving.Id));
        var left = stopwatch.Elapsed;
        cluster.Log($"{leaving.Name} left gracefully and was removed after {left.TotalMilliseconds:F0} ms.");
        left.Should().BeLessThan(LeaveTimeout);
        await leaving.WaitForExitAsync(TimeSpan.FromSeconds(15));

        // A killed follower, with 4 voters, is demoted after StaleNodeTimeout, then removed as a
        // stale learner after another StaleNodeTimeout.
        var killed = await FollowerAsync(cluster);
        stopwatch.Restart();
        killed.Kill();
        await WaitUntilAsync(cluster, $"{killed.Name} to be demoted", StaleNodeTimeout + Slack, s => !s.Voters.Contains(killed.Id));
        var demoted = stopwatch.Elapsed;
        await WaitUntilAsync(cluster, $"{killed.Name} to be removed", StaleNodeTimeout + Slack, s => !s.IsMember(killed.Id));
        var removed = stopwatch.Elapsed;
        cluster.Log($"{killed.Name} killed: demoted after {demoted.TotalMilliseconds:F0} ms, removed after {removed.TotalMilliseconds:F0} ms.");
        demoted.Should().BeGreaterThan(StaleNodeTimeout - Slack, "the leader last heard from it just before the kill");
        removed.Should().BeGreaterThan(demoted + StaleNodeTimeout - Slack, "demotion restarts its clock");
        (await cluster.TryGetLeaderAsync())!.Voters.Should().HaveCount(MinVoters);

        // With 3 voters, a killed follower stays a voter: removing it would go below MinVoters. The
        // leader reports itself degraded, and the two live voters still commit writes.
        var keptVoter = await FollowerAsync(cluster);
        keptVoter.Kill();
        var (degraded, _) = await WaitUntilAsync(cluster, "the leader to report itself degraded", StaleNodeTimeout + Slack, static s => s.IsDegraded);
        degraded.Voters.Should().Contain(keptVoter.Id).And.HaveCount(MinVoters);
        await Task.Delay(StaleNodeTimeout, Ct);
        var leader = await cluster.TryGetLeaderAsync();
        leader.Should().NotBeNull();
        leader!.Voters.Should().Contain(keptVoter.Id).And.HaveCount(MinVoters);
        leader.IsDegraded.Should().BeTrue();
        cluster.Log($"{keptVoter.Name} killed with {MinVoters} voters: still a voter {StaleNodeTimeout.TotalSeconds:F0} s after the leader reported itself degraded.");

        var before = load.Acknowledged;
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        await load.StopAsync();
        load.Acknowledged.Should().BeGreaterThan(before, "two of three voters are a quorum");
        await load.VerifyAsync(TimeSpan.FromSeconds(10));
    }

    private static Task<(NodeStatus Value, TimeSpan Elapsed)> WaitForVoterAsync(TestCluster cluster, NodeProcess node) =>
        WaitUntilAsync(cluster, $"{node.Name} to become a voter", TimeSpan.FromSeconds(30), s => s.Voters.Contains(node.Id));

    /// <summary>Waits until the current leader's status satisfies <paramref name="condition"/>.</summary>
    private static Task<(NodeStatus Value, TimeSpan Elapsed)> WaitUntilAsync(
        TestCluster cluster,
        string what,
        TimeSpan timeout,
        Func<NodeStatus, bool> condition) =>
        cluster.WaitForAsync(what, timeout, async () => await cluster.TryGetLeaderAsync() is { } leader && condition(leader) ? leader : null);

    private static async Task<NodeProcess> FollowerAsync(TestCluster cluster)
    {
        var leader = await cluster.TryGetLeaderAsync();
        leader.Should().NotBeNull();
        return cluster.Running.First(n => n.Id != leader!.Id && leader.Voters.Contains(n.Id));
    }
}
