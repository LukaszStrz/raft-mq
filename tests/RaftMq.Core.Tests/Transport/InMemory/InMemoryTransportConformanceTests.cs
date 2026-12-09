using RaftMq.Transport;
using RaftMq.Transport.Conformance;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests.Transport.InMemory;

public sealed class InMemoryTransportConformanceTests : TransportConformanceTests
{
    // One hub per test class instance (xUnit creates one per test), so parallel tests never share nodes.
    private readonly InMemoryTransportHub _hub = new();

    protected override ValueTask<ITransport> CreateTransportAsync() =>
        ValueTask.FromResult<ITransport>(new InMemoryTransport(_hub));
}
