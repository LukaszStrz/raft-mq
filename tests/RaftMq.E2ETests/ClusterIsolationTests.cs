namespace RaftMq.E2ETests;

/// <summary>Spec Success Criterion 4: two clusters with different names on one vhost never interfere.</summary>
[Trait("Category", "E2E")]
[Collection(E2EGroup.Name)]
public sealed class ClusterIsolationTests(RabbitMqBroker broker) : E2ETestBase(broker)
{
    [Fact]
    public async Task Two_clusters_on_the_same_vhost_form_separately_and_never_interfere()
    {
        await using var a = NewCluster("a");
        await using var b = NewCluster("b");

        // Both start at the same time, each expecting three members: a node that joined the other
        // cluster's bootstrap would leave one of them short.
        await Task.WhenAll(a.StartAsync(3), b.StartAsync(3));
        var ((leaderA, _), (leaderB, _)) = (await a.WaitForFormedAsync(TimeSpan.FromSeconds(30)), await b.WaitForFormedAsync(TimeSpan.FromSeconds(30)));
        a.Log($"Cluster {a.Name}: leader {leaderA.Id[..8]}, voters {string.Join(", ", leaderA.Voters.Select(static v => v[..8]))}.");
        b.Log($"Cluster {b.Name}: leader {leaderB.Id[..8]}, voters {string.Join(", ", leaderB.Voters.Select(static v => v[..8]))}.");
        leaderA.Voters.Should().NotIntersectWith(leaderB.Voters);
        leaderA.Learners.Should().BeEmpty();
        leaderB.Learners.Should().BeEmpty();

        // Writes stay in their own cluster.
        await using (var loadA = WriteLoad.Start(a, "a"))
        await using (var loadB = WriteLoad.Start(b, "b"))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            await loadA.StopAsync();
            await loadB.StopAsync();
            await loadA.VerifyAsync(TimeSpan.FromSeconds(10));
            await loadB.VerifyAsync(TimeSpan.FromSeconds(10));
        }

        var itemsA = (await a.Running[0].TryGetItemsAsync())!;
        var itemsB = (await b.Running[0].TryGetItemsAsync())!;
        itemsA.Keys.Should().OnlyContain(static k => k.StartsWith("a-", StringComparison.Ordinal));
        itemsB.Keys.Should().OnlyContain(static k => k.StartsWith("b-", StringComparison.Ordinal));

        // An election in one cluster leaves the other untouched: same leader, same term.
        a.Node(leaderA.Id).Kill();
        var (nextA, _) = await a.WaitForAsync($"a new leader in {a.Name}", TimeSpan.FromSeconds(30), async () =>
            await a.TryGetAgreedLeaderAsync() is { } leader && leader.Id != leaderA.Id ? leader : null);
        a.Log($"Cluster {a.Name}: leader killed, {nextA.Id[..8]} leads term {nextA.Term}.");
        var afterB = await b.TryGetAgreedLeaderAsync();
        afterB.Should().NotBeNull();
        afterB!.Id.Should().Be(leaderB.Id);
        afterB.Term.Should().Be(leaderB.Term);
        afterB.Voters.Should().BeEquivalentTo(leaderB.Voters);
        nextA.Voters.Should().BeEquivalentTo(leaderA.Voters, "the killed voter stays until StaleNodeTimeout");
    }
}
