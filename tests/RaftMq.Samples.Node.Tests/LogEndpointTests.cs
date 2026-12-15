using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace RaftMq.Samples.Node.Tests;

public sealed class LogEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_node_shows_its_own_log_with_writes_decoded()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(3, "3");
        var leader = await SampleCluster.WaitForLeaderAsync(nodes);
        (await nodes[0].Http.PutAsync(Uri("/kv/color"), Text("blue"), Ct)).EnsureSuccessStatusCode();
        (await nodes[0].Http.DeleteAsync(Uri("/kv/color"), Ct)).EnsureSuccessStatusCode();

        foreach (var node in nodes)
        {
            LogResponse log = null!;
            await SampleCluster.EventuallyAsync(async () =>
            {
                log = (await node.Http.GetFromJsonAsync(Uri("/log"), ControlJsonContext.Default.LogResponse, Ct))!;
                return log.Entries.Count(static e => e.Operation is not null) == 2 && log.AppliedIndex >= log.LastIndex;
            });

            log.Id.Should().Be((await node.StatusAsync())!.Id);
            log.SnapshotIndex.Should().Be(0);
            log.Entries.Select(static e => e.Index).Should().BeInAscendingOrder();
            log.Entries[^1].Index.Should().Be(log.LastIndex);
            log.Entries.Should().Contain(static e => e.Kind == "NoOp");
            log.Entries.Where(static e => e.Kind == "Configuration").Should().AllSatisfy(static e => e.Voters.Should().NotBeEmpty());

            var writes = log.Entries.Where(static e => e.Kind == "Command").ToList();
            writes[0].Should().BeEquivalentTo(new { Operation = "set", Key = "color", Value = "blue", ValueBytes = 4, Truncated = false });
            writes[1].Should().BeEquivalentTo(new { Operation = "delete", Key = "color", Value = (string?)null });
            writes.Should().AllSatisfy(static e => e.Proposal.Should().NotBeNullOrEmpty());
            writes.Should().AllSatisfy(e => e.Term.Should().Be(leader.Term));
        }
    }

    [Fact]
    public async Task Pages_by_index_and_limit()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(1, "single");
        await SampleCluster.WaitForLeaderAsync(nodes);
        var node = nodes[0];
        for (var i = 0; i < 6; i++)
        {
            (await node.Http.PutAsync(Uri($"/kv/k{i}"), Text("v"), Ct)).EnsureSuccessStatusCode();
        }

        var newest = (await node.Http.GetFromJsonAsync(Uri("/log?limit=3"), ControlJsonContext.Default.LogResponse, Ct))!;
        newest.Entries.Select(static e => e.Index).Should().Equal(newest.LastIndex - 2, newest.LastIndex - 1, newest.LastIndex);

        var first = (await node.Http.GetFromJsonAsync(Uri("/log?from=1&limit=2"), ControlJsonContext.Default.LogResponse, Ct))!;
        first.Entries.Select(static e => e.Index).Should().Equal(1, 2);

        var capped = (await node.Http.GetFromJsonAsync(Uri("/log?from=1&limit=100000"), ControlJsonContext.Default.LogResponse, Ct))!;
        capped.Entries.Length.Should().BeLessThanOrEqualTo(LogEndpoint.MaxLimit);

        (await node.Http.GetAsync(Uri("/log?limit=0"), Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await node.Http.GetAsync(Uri("/log?from=0"), Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Long_values_are_cut_but_their_size_is_shown()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(1, "single");
        await SampleCluster.WaitForLeaderAsync(nodes);
        var big = new string('x', 10_000);
        (await nodes[0].Http.PutAsync(Uri("/kv/big"), Text(big), Ct)).EnsureSuccessStatusCode();

        var log = (await nodes[0].Http.GetFromJsonAsync(Uri("/log"), ControlJsonContext.Default.LogResponse, Ct))!;

        var write = log.Entries.Single(static e => e.Key == "big");
        write.Value.Should().HaveLength(LogEndpoint.MaxShownChars);
        write.ValueBytes.Should().Be(10_000);
        write.Truncated.Should().BeTrue();
    }

    [Theory]
    [InlineData(10, 10, false)]
    [InlineData(LogEndpoint.MaxShownChars, LogEndpoint.MaxShownChars, false)]
    [InlineData(LogEndpoint.MaxShownChars + 1, LogEndpoint.MaxShownChars, true)]
    [InlineData(LogEndpoint.MaxShownChars * 10, LogEndpoint.MaxShownChars, true)]
    public void Shorten_cuts_text_to_the_limit(int length, int shown, bool cut)
    {
        var (text, wasCut) = LogEndpoint.Shorten(Encoding.UTF8.GetBytes(new string('é', length)));

        text.Should().HaveLength(shown);
        wasCut.Should().Be(cut);
    }

    [Fact]
    public void Shorten_never_splits_a_surrogate_pair()
    {
        // 255 ASCII characters, then an emoji whose two UTF-16 chars straddle the limit.
        var value = new string('a', LogEndpoint.MaxShownChars - 1) + "😀" + "tail";

        var (text, cut) = LogEndpoint.Shorten(Encoding.UTF8.GetBytes(value));

        cut.Should().BeTrue();
        text.Should().Be(new string('a', LogEndpoint.MaxShownChars - 1));
    }

    private static Uri Uri(string path) => new(path, UriKind.Relative);

    private static StringContent Text(string value) => new(value, Encoding.UTF8, "text/plain");
}
