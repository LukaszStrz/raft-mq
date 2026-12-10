namespace RaftMq.Transport.RabbitMQ.Tests;

public sealed class RabbitMqTopologyTests
{
    [Fact]
    public void Names_follow_the_spec_mapping()
    {
        var node = NodeId.Parse("0123456789abcdef0123456789abcdef");

        RabbitMqTopology.RpcExchange("orders").Should().Be("raftmq.orders.rpc");
        RabbitMqTopology.ControlExchange("orders").Should().Be("raftmq.orders.control");
        RabbitMqTopology.Inbox("orders", node).Should().Be("raftmq.orders.node.0123456789abcdef0123456789abcdef");
        RabbitMqTopology.RoutingKey(node).Should().Be("0123456789abcdef0123456789abcdef");
    }

    [Fact]
    public void Cluster_names_up_to_the_RabbitMQ_name_limit_are_accepted()
    {
        // "raftmq." + cluster + ".node." + 32 hex digits = 45 bytes + cluster.
        var longest = new string('c', RabbitMqTopology.MaxNameBytes - 45);

        var validate = () => RabbitMqTopology.ValidateClusterName(longest, "cluster");
        var tooLong = () => RabbitMqTopology.ValidateClusterName(longest + "c", "cluster");

        validate.Should().NotThrow();
        tooLong.Should().Throw<ArgumentException>().WithParameterName("cluster");
    }

    [Fact]
    public void Cluster_name_length_counts_utf8_bytes()
    {
        // 'ł' is two bytes in UTF-8.
        var cluster = new string('ł', ((RabbitMqTopology.MaxNameBytes - 45) / 2) + 1);

        var validate = () => RabbitMqTopology.ValidateClusterName(cluster, "cluster");

        validate.Should().Throw<ArgumentException>();
    }
}
