using RaftMq.Transport.Conformance;

namespace RaftMq.Transport.RabbitMQ.Tests;

// Every test uses its own random cluster names, so all tests share one broker.
public sealed class RabbitMqTransportConformanceTests : TransportConformanceTests
{
    protected override ValueTask<ITransport> CreateTransportAsync() =>
        ValueTask.FromResult<ITransport>(new RabbitMqTransport(RabbitMqTestBroker.Options()));

    protected override async ValueTask<bool> ForceDisconnectAsync(string cluster, NodeId node, CancellationToken ct) =>
        await RabbitMqManagementApi.CloseConnectionsAsync(cluster, node, ct);
}
