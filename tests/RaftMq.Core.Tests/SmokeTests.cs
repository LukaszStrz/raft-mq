using RaftMq.Transport.RabbitMQ;

namespace RaftMq.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void Core_assembly_loads()
    {
        Assert.Equal("raft-mq", RaftMqInfo.Name);
    }

    [Fact]
    public void RabbitMq_transport_assembly_loads()
    {
        Assert.Equal("rabbitmq", RabbitMqTransportInfo.Name);
    }
}
