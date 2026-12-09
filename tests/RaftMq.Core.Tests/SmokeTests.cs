using RaftMq.Transport.RabbitMQ;

namespace RaftMq.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void Core_assembly_loads()
    {
        RaftMqInfo.Name.Should().Be("raft-mq");
    }

    [Fact]
    public void RabbitMq_transport_assembly_loads()
    {
        RabbitMqTransportInfo.Name.Should().Be("rabbitmq");
    }
}
