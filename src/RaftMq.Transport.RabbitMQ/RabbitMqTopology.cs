using System.Text;

namespace RaftMq.Transport.RabbitMQ;

/// <summary>
/// Names of the RabbitMQ objects a cluster uses (see the spec's "RabbitMQ mapping").
/// </summary>
/// <remarks>
/// Each name ends in a fixed suffix (<c>.rpc</c>, <c>.control</c>, or <c>.node.</c> plus 32 hex
/// digits), so two different cluster names never map to the same object, even when a cluster name
/// contains dots.
/// </remarks>
internal static class RabbitMqTopology
{
    /// <summary>
    /// The longest queue or exchange name RabbitMQ accepts, in UTF-8 bytes.
    /// </summary>
    public const int MaxNameBytes = 255;

    public static string RpcExchange(string cluster) => $"raftmq.{cluster}.rpc";

    public static string ControlExchange(string cluster) => $"raftmq.{cluster}.control";

    public static string Inbox(string cluster, NodeId node) => $"raftmq.{cluster}.node.{node}";

    public static string RoutingKey(NodeId node) => node.ToString();

    /// <summary>
    /// Throws when a cluster name makes a queue or exchange name too long for RabbitMQ. The inbox
    /// name is the longest of the three.
    /// </summary>
    public static void ValidateClusterName(string cluster, string paramName)
    {
        var bytes = Encoding.UTF8.GetByteCount(Inbox(cluster, NodeId.New()));
        if (bytes > MaxNameBytes)
        {
            throw new ArgumentException(
                $"The cluster name is too long for RabbitMQ: the inbox queue name would be {bytes} UTF-8 bytes, more than {MaxNameBytes}.",
                paramName);
        }
    }
}
