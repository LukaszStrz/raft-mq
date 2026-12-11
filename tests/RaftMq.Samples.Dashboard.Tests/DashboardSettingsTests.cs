using Microsoft.Extensions.Configuration;
using RaftMq.Samples.Dashboard.Processes;

namespace RaftMq.Samples.Dashboard.Tests;

public sealed class DashboardSettingsTests
{
    [Fact]
    public void Defaults_run_the_demo_cluster_with_the_node_next_to_the_dashboard()
    {
        var settings = DashboardSettings.From(Configuration());

        settings.Cluster.Should().Be("demo");
        settings.RabbitMq.Should().BeNull();
        settings.NodeAssembly.Should().Be(Path.Combine(AppContext.BaseDirectory, "RaftMq.Samples.Node.dll"));
        settings.StopTimeout.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Command_line_options_are_read()
    {
        var settings = DashboardSettings.From(Configuration(
            "--cluster", "other", "--rabbitmq", "amqp://u:p@broker:5672", "--node-assembly", "node.dll", "--stop-timeout", "5"));

        settings.Cluster.Should().Be("other");
        settings.RabbitMq.Should().Be("amqp://u:p@broker:5672");
        settings.NodeAssembly.Should().Be(Path.GetFullPath("node.dll"));
        settings.StopTimeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void The_node_assembly_ships_with_the_dashboard()
    {
        // The dashboard references the node project, so `dotnet run` finds the node next to it.
        File.Exists(DashboardSettings.From(Configuration()).NodeAssembly).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"title":"TimeoutException","status":504,"detail":"The cluster did not remove the node."}""", "The cluster did not remove the node.")]
    [InlineData("plain text", "plain text")]
    [InlineData("", "")]
    public void Control_errors_show_the_problem_detail(string body, string expected) =>
        HttpNodeControlClient.Detail(body).Should().Be(expected);

    private static IConfiguration Configuration(params string[] args) =>
        new ConfigurationBuilder().AddCommandLine(args).Build();
}
