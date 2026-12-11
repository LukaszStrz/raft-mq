using Microsoft.Extensions.Configuration;

namespace RaftMq.Samples.Node.Tests;

public sealed class NodeSettingsTests
{
    [Fact]
    public void Defaults_suit_three_nodes_started_by_hand()
    {
        var settings = NodeSettings.From(Configuration());

        settings.Cluster.Should().Be("demo");
        settings.NodeId.Should().BeNull();
        settings.RabbitMq.Should().Be("amqp://guest:guest@localhost:5672");
        settings.Port.Should().Be(0);
        settings.Bootstrap.ToString().Should().Be("ExpectInitialMembers(3)");
        settings.Storage.Should().BeNull();
        settings.LeaveOnShutdown.Should().BeTrue();
    }

    [Fact]
    public void Command_line_options_are_read()
    {
        var id = NodeId.New();

        var settings = NodeSettings.From(Configuration(
            "--cluster", "other", "--node-id", id.ToString(), "--rabbitmq", "amqp://u:p@broker:5672",
            "--port", "5100", "--bootstrap", "single", "--leave-on-shutdown", "false"));

        settings.Cluster.Should().Be("other");
        settings.NodeId.Should().Be(id);
        settings.RabbitMq.Should().Be("amqp://u:p@broker:5672");
        settings.Port.Should().Be(5100);
        settings.Bootstrap.Should().BeSameAs(BootstrapMode.Single);
        settings.LeaveOnShutdown.Should().BeFalse();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("three")]
    public void An_invalid_bootstrap_value_is_refused(string value)
    {
        var read = () => NodeSettings.From(Configuration("--bootstrap", value));

        read.Should().Throw<FormatException>().WithMessage("*--bootstrap*");
    }

    [Fact]
    public void File_storage_keeps_the_node_id_and_does_not_leave_on_shutdown()
    {
        var directory = Path.Combine(Path.GetTempPath(), "raftmq-sample-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = NodeSettings.From(Configuration("--storage", directory));

            var first = settings.ResolveNodeId();
            var second = NodeSettings.From(Configuration("--storage", directory)).ResolveNodeId();

            settings.Storage.Should().Be(Path.GetFullPath(directory));
            settings.LeaveOnShutdown.Should().BeFalse();
            first.Should().NotBeNull();
            second.Should().Be(first);
            File.ReadAllText(Path.Combine(directory, NodeSettings.NodeIdFileName)).Should().Be(first.ToString());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void A_configured_node_id_wins_over_the_stored_one()
    {
        var id = NodeId.New();
        var settings = NodeSettings.From(Configuration("--node-id", id.ToString(), "--storage", Path.GetTempPath()));

        settings.ResolveNodeId().Should().Be(id);
    }

    [Fact]
    public void Port_zero_resolves_to_a_free_port()
    {
        var settings = NodeSettings.From(Configuration());

        settings.ResolvePort().Should().BePositive();
    }

    [Fact]
    public void Parent_process_id_is_read()
    {
        NodeSettings.From(Configuration()).ParentProcessId.Should().BeNull();
        NodeSettings.From(Configuration("--parent-pid", "4242")).ParentProcessId.Should().Be(4242);
    }

    private static IConfiguration Configuration(params string[] args) =>
        new ConfigurationBuilder().AddCommandLine(args).Build();
}
