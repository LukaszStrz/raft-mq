namespace RaftMq.Transport.RabbitMQ.Tests;

/// <summary>
/// The broker the tests connect to: <c>RAFTMQ_RABBITMQ_URI</c>, or a local broker with the guest account.
/// </summary>
internal static class RabbitMqTestBroker
{
    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("RAFTMQ_RABBITMQ_URI") is { Length: > 0 } uri
            ? uri
            : RabbitMqTransportOptions.DefaultConnectionString;

    public static RabbitMqTransportOptions Options() => new() { ConnectionString = ConnectionString };
}
