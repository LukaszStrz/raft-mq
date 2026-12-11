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
        settings.PollInterval.Should().Be(TimeSpan.FromSeconds(1));
        settings.RabbitMqManagement.Should().Be(new Uri("http://localhost:15672/"));
        settings.ObserverConnectionString.Should().Be("amqp://guest:guest@localhost:5672");
    }

    [Fact]
    public void Command_line_options_are_read()
    {
        var settings = DashboardSettings.From(Configuration(
            "--cluster", "other", "--rabbitmq", "amqp://u:p@broker:5672", "--node-assembly", "node.dll", "--stop-timeout", "5",
            "--poll-interval", "0.5", "--rabbitmq-management", "https://mgmt.example:8443/"));

        settings.Cluster.Should().Be("other");
        settings.RabbitMq.Should().Be("amqp://u:p@broker:5672");
        settings.NodeAssembly.Should().Be(Path.GetFullPath("node.dll"));
        settings.StopTimeout.Should().Be(TimeSpan.FromSeconds(5));
        settings.PollInterval.Should().Be(TimeSpan.FromMilliseconds(500));
        settings.RabbitMqManagement.Should().Be(new Uri("https://mgmt.example:8443/"));
        settings.ObserverConnectionString.Should().Be("amqp://u:p@broker:5672");
    }

    [Fact]
    public void Without_the_option_the_broker_comes_from_the_aspire_connection_string()
    {
        var settings = DashboardSettings.From(Configuration(
            "--ConnectionStrings:rabbitmq", "amqp://u:p@localhost:32771"));

        settings.RabbitMq.Should().Be("amqp://u:p@localhost:32771");
        settings.ObserverConnectionString.Should().Be("amqp://u:p@localhost:32771");
    }

    [Fact]
    public void The_option_wins_over_the_aspire_connection_string()
    {
        var settings = DashboardSettings.From(Configuration(
            "--rabbitmq", "amqp://u:p@broker:5672", "--ConnectionStrings:rabbitmq", "amqp://u:p@localhost:32771"));

        settings.RabbitMq.Should().Be("amqp://u:p@broker:5672");
    }

    [Fact]
    public void The_management_link_defaults_to_the_brokers_host()
    {
        var settings = DashboardSettings.From(Configuration("--rabbitmq", "amqp://u:p@broker:5672/vhost"));

        settings.RabbitMqManagement.Should().Be(new Uri("http://broker:15672/"));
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
