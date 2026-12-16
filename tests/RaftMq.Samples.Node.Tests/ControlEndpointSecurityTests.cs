using System.Net;
using System.Net.Http.Json;

namespace RaftMq.Samples.Node.Tests;

/// <summary>
/// The control endpoint refuses DNS rebinding (a foreign Host header) and browser CSRF (a cross-origin
/// change), while curl-style requests, as the dashboard sends them, keep working.
/// </summary>
public sealed class ControlEndpointSecurityTests
{
    [Theory]
    [InlineData("GET", "/status")]
    [InlineData("GET", "/kv")]
    [InlineData("POST", "/network/pause")]
    public async Task A_foreign_host_header_is_refused(string method, string path)
    {
        await using var cluster = new SampleCluster();
        var node = (await cluster.StartAsync(1, "single"))[0];

        using var response = await node.Http.SendAsync(Request(method, path, host: "evil.example"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await node.StatusAsync())!.NetworkPaused.Should().BeFalse();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("[::1]")]
    public async Task Loopback_host_headers_are_accepted(string host)
    {
        await using var cluster = new SampleCluster();
        var node = (await cluster.StartAsync(1, "single"))[0];

        using var response = await node.Http.SendAsync(Request("POST", "/network/pause", host: host), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await node.StatusAsync())!.NetworkPaused.Should().BeTrue();
    }

    [Fact]
    public async Task AllowedHosts_replaces_the_default_list()
    {
        await using var cluster = new SampleCluster();
        var node = (await cluster.StartAsync(1, "single", "--AllowedHosts", "node.example"))[0];

        using var allowed = await node.Http.SendAsync(Request("GET", "/alive", host: "node.example"), Ct);
        using var loopback = await node.Http.SendAsync(Request("GET", "/alive"), Ct);

        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        loopback.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task In_a_codespace_its_forwarded_port_host_is_accepted()
    {
        await using var cluster = new SampleCluster();
        var node = (await cluster.StartAsync(
            1,
            "single",
            "--CODESPACES", "true",
            "--GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN", "app.github.dev"))[0];

        using var forwarded = await node.Http.SendAsync(Request("GET", "/alive", host: "my-codespace-5101.app.github.dev"), Ct);
        using var loopback = await node.Http.SendAsync(Request("GET", "/alive"), Ct);
        using var foreign = await node.Http.SendAsync(Request("GET", "/alive", host: "evil.example"), Ct);

        forwarded.StatusCode.Should().Be(HttpStatusCode.OK);
        loopback.StatusCode.Should().Be(HttpStatusCode.OK);
        foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("POST", "/network/pause", "Sec-Fetch-Site", "cross-site")]
    [InlineData("POST", "/network/pause", "Origin", "http://evil.example")]
    [InlineData("POST", "/network/resume", "Sec-Fetch-Site", "cross-site")]
    [InlineData("PUT", "/kv/color", "Sec-Fetch-Site", "cross-site")]
    [InlineData("DELETE", "/kv/color", "Origin", "http://evil.example")]
    public async Task A_cross_origin_change_is_refused(string method, string path, string header, string value)
    {
        await using var cluster = new SampleCluster();
        var node = (await cluster.StartAsync(1, "single"))[0];
        await SampleCluster.WaitForLeaderAsync([node]);

        var request = Request(method, path);
        request.Headers.Add(header, value);
        using var response = await node.Http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await node.StatusAsync())!.NetworkPaused.Should().BeFalse();
        (await node.Http.GetAsync(new Uri("/kv/color", UriKind.Relative), Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_cross_site_leave_is_refused_and_the_node_keeps_running()
    {
        await using var cluster = new SampleCluster();
        var nodes = await cluster.StartAsync(3, "3");
        await SampleCluster.WaitForLeaderAsync(nodes);
        var node = nodes[0];

        var request = Request("POST", "/leave");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        request.Headers.Add("Origin", "http://evil.example");
        using var response = await node.Http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        node.App.Lifetime.ApplicationStopping.IsCancellationRequested.Should().BeFalse();
        (await SampleCluster.WaitForLeaderAsync(nodes)).Voters.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_same_origin_change_is_accepted()
    {
        await using var cluster = new SampleCluster();
        var node = (await cluster.StartAsync(1, "single"))[0];

        var request = Request("POST", "/network/pause");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Origin", node.Http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        using var response = await node.Http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync(ControlJsonContext.Default.NetworkResponse, Ct))!.Paused.Should().BeTrue();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Request(string method, string path, string? host = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (method is "PUT")
        {
            request.Content = new StringContent("blue");
        }

        if (host is not null)
        {
            request.Headers.Host = host;
        }

        return request;
    }
}
