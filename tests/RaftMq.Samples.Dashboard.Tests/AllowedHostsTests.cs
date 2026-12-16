using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace RaftMq.Samples.Dashboard.Tests;

/// <summary>
/// The dashboard's Host header check against DNS rebinding, on a web app built like the dashboard's
/// (<see cref="WebApplication.CreateBuilder(string[])"/> and <see cref="DashboardSettings.LocalHosts"/>).
/// </summary>
public sealed class AllowedHostsTests
{
    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:5100")]
    [InlineData("127.0.0.1:5100")]
    [InlineData("[::1]:5100")]
    [InlineData("dashboard.dev.localhost:5100")]
    public async Task Local_hosts_are_accepted(string host) =>
        (await GetAsync([], host)).Should().Be(HttpStatusCode.OK);

    [Theory]
    [InlineData("evil.example")]
    [InlineData("localhost.evil.example")]
    [InlineData("my-codespace-5100.app.github.dev")]
    public async Task Other_hosts_are_refused(string host) =>
        (await GetAsync([], host)).Should().Be(HttpStatusCode.BadRequest);

    [Fact]
    public async Task AllowedHosts_star_turns_the_check_off() =>
        (await GetAsync(["--AllowedHosts", "*"], "evil.example")).Should().Be(HttpStatusCode.OK);

    [Fact]
    public async Task AllowedHosts_replaces_the_default_list()
    {
        string[] args = ["--AllowedHosts", "dashboard.example;*.lan"];

        (await GetAsync(args, "dashboard.example")).Should().Be(HttpStatusCode.OK);
        (await GetAsync(args, "pi.lan:5100")).Should().Be(HttpStatusCode.OK);
        (await GetAsync(args, "localhost")).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task In_a_codespace_its_forwarded_ports_are_accepted()
    {
        string[] args = ["--CODESPACES", "true", "--GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN", "app.github.dev"];

        (await GetAsync(args, "my-codespace-5100.app.github.dev")).Should().Be(HttpStatusCode.OK);
        (await GetAsync(args, "localhost:5100")).Should().Be(HttpStatusCode.OK);
        (await GetAsync(args, "evil.example")).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Outside_a_codespace_the_forwarding_domain_alone_adds_nothing() =>
        (await GetAsync(["--GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN", "app.github.dev"], "my-codespace-5100.app.github.dev"))
            .Should().Be(HttpStatusCode.BadRequest);

    private static async Task<HttpStatusCode> GetAsync(string[] args, string host)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder([.. args, "--Logging:LogLevel:Default", "None"]);
        builder.UseDefaultAllowedHosts(DashboardSettings.LocalHosts);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/", () => Results.Ok());
        await app.StartAsync(ct);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
            request.Headers.Host = host;
            using var response = await http.SendAsync(request, ct);
            return response.StatusCode;
        }
        finally
        {
            await app.StopAsync(ct);
        }
    }
}
