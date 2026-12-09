using RaftMq.Transport;

namespace RaftMq.Tests.Transport;

public sealed class TransportContractTests
{
    private static readonly string[] BrokerAssemblyPrefixes =
        ["RabbitMQ", "Confluent", "Kafka", "NATS", "Azure.Messaging", "AWSSDK", "StackExchange.Redis"];

    [Fact]
    public void Core_references_no_broker_library()
    {
        var references = typeof(ITransport).Assembly.GetReferencedAssemblies().Select(a => a.Name!);

        references.Should().NotContain(name =>
            BrokerAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Transport_states_are_the_spec_list()
    {
        Enum.GetNames<TransportState>().Should().Equal("NotStarted", "Connected", "Reconnecting", "Faulted");
        default(TransportState).Should().Be(TransportState.NotStarted);
    }

    [Fact]
    public async Task Context_carries_cluster_node_and_callback()
    {
        var self = NodeId.New();
        InboundMessage? received = null;
        var context = new TransportContext("orders", self, m =>
        {
            received = m;
            return ValueTask.CompletedTask;
        });

        await context.OnMessage(new InboundMessage(new byte[] { 1, 2, 3 }));

        context.ClusterName.Should().Be("orders");
        context.Self.Should().Be(self);
        received.Should().NotBeNull();
        received!.Value.Payload.ToArray().Should().Equal(1, 2, 3);
    }
}
