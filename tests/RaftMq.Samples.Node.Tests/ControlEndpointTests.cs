using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace RaftMq.Samples.Node.Tests;

public sealed class ControlEndpointTests
{
    [Fact]
    public async Task Three_nodes_form_a_cluster_and_a_write_through_any_node_reaches_all()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(3, "3");
        var leader = await SampleCluster.WaitForLeaderAsync(nodes);
        var follower = nodes.First(node => node.StatusAsync().Result!.Id != leader.Id);

        var put = await follower.Http.PutAsync(Uri("/kv/color"), Text("blue"), Ct);
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        var write = await put.Content.ReadFromJsonAsync(ControlJsonContext.Default.WriteResponse, Ct);
        write.Should().Be(new WriteResponse("color", null));

        var overwrite = await follower.Http.PutAsync(Uri("/kv/color"), Text("green"), Ct);
        (await overwrite.Content.ReadFromJsonAsync(ControlJsonContext.Default.WriteResponse, Ct))!.Previous.Should().Be("blue");

        foreach (var node in nodes)
        {
            (await node.Http.GetStringAsync(Uri("/kv/color?consistent=true"), Ct)).Should().Be("green");
            var items = await node.Http.GetFromJsonAsync(Uri("/kv?consistent=true"), ControlJsonContext.Default.DictionaryStringString, Ct);
            items.Should().Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["color"] = "green" });
        }

        var status = await follower.StatusAsync();
        status!.Cluster.Should().Be(cluster.ClusterName);
        status.AppliedIndex.Should().BeGreaterThanOrEqualTo(2);
        status.Storage.Should().Be("memory");
        status.ControlUrl.Should().Be(follower.Http.BaseAddress!.ToString().TrimEnd('/'));
        status.NetworkPaused.Should().BeFalse();
    }

    [Fact]
    public async Task Delete_removes_a_key_and_a_missing_key_is_not_found()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(1, "single");
        await SampleCluster.WaitForLeaderAsync(nodes);
        var node = nodes[0];

        await node.Http.PutAsync(Uri("/kv/k"), Text("v"), Ct);
        var delete = await node.Http.DeleteAsync(Uri("/kv/k"), Ct);

        (await delete.Content.ReadFromJsonAsync(ControlJsonContext.Default.WriteResponse, Ct))!.Previous.Should().Be("v");
        (await node.Http.GetAsync(Uri("/kv/k"), Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_value_over_the_limit_is_refused()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(1, "single");
        await SampleCluster.WaitForLeaderAsync(nodes);

        var put = await nodes[0].Http.PutAsync(Uri("/kv/big"), Text(new string('x', ControlEndpoints.MaxValueBytes + 1)), Ct);

        put.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task A_paused_leader_loses_leadership_and_rejoins_after_resume()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(3, "3");
        var leader = await SampleCluster.WaitForLeaderAsync(nodes);
        var paused = await NodeWithIdAsync(nodes, leader.Id);
        var others = nodes.Where(node => node != paused).ToList();

        var pause = await paused.Http.PostAsync(Uri("/network/pause"), null, Ct);
        (await pause.Content.ReadFromJsonAsync(ControlJsonContext.Default.NetworkResponse, Ct))!.Paused.Should().BeTrue();

        await SampleCluster.EventuallyAsync(async () =>
        {
            var statuses = await Task.WhenAll(others.Select(static node => node.StatusAsync()));
            return statuses.Any(static status => status is { Role: "Leader" }) && statuses.All(status => status!.LeaderId != leader.Id);
        });
        (await paused.StatusAsync())!.NetworkPaused.Should().BeTrue();

        var resume = await paused.Http.PostAsync(Uri("/network/resume"), null, Ct);
        (await resume.Content.ReadFromJsonAsync(ControlJsonContext.Default.NetworkResponse, Ct))!.DroppedWhilePaused.Should().BePositive();

        var newLeader = await SampleCluster.WaitForLeaderAsync(nodes);
        newLeader.Id.Should().NotBe(leader.Id);
    }

    [Fact]
    public async Task Leave_removes_the_node_from_the_cluster_and_stops_its_process()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(3, "3");
        var leader = await SampleCluster.WaitForLeaderAsync(nodes);
        var leaving = nodes.First(node => node.StatusAsync().Result!.Id != leader.Id);
        var leavingId = (await leaving.StatusAsync())!.Id;
        var stopped = new TaskCompletionSource();
        leaving.App.Lifetime.ApplicationStopping.Register(stopped.SetResult);

        var leave = await leaving.Http.PostAsync(Uri("/leave"), null, Ct);

        leave.StatusCode.Should().Be(HttpStatusCode.OK);
        (await leave.Content.ReadFromJsonAsync(ControlJsonContext.Default.LeaveResponse, Ct)).Should().Be(new LeaveResponse(leavingId, Stopping: true));
        await stopped.Task.WaitAsync(SampleCluster.WaitTimeout, Ct);
        await leaving.DisposeAsync();
        var remaining = nodes.Where(node => node != leaving).ToList();
        var status = await SampleCluster.WaitForLeaderAsync(remaining);
        status.Voters.Should().NotContain(leavingId);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Uri Uri(string path) => new(path, UriKind.Relative);

    private static StringContent Text(string value) => new(value, Encoding.UTF8, "text/plain");

    private static async Task<SampleNode> NodeWithIdAsync(IEnumerable<SampleNode> nodes, string id)
    {
        foreach (var node in nodes)
        {
            if ((await node.StatusAsync())?.Id == id)
            {
                return node;
            }
        }

        throw new InvalidOperationException($"No node has id {id}.");
    }
}
