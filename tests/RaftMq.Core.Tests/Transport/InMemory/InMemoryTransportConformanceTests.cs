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

/// <summary>
/// The conformance suite over a hub built for fault injection (seeded random, fake clock) whose
/// policy is <see cref="FaultPolicy.None"/>, and over which a partition was cut and healed: a
/// fault-free configuration must behave exactly like a plain hub.
/// </summary>
public sealed class FaultFreeInMemoryTransportConformanceTests : TransportConformanceTests
{
    private readonly InMemoryTransportHub _hub = CreateHub();

    protected override ValueTask<ITransport> CreateTransportAsync() =>
        ValueTask.FromResult<ITransport>(new InMemoryTransport(_hub));

    private static InMemoryTransportHub CreateHub()
    {
        var hub = new InMemoryTransportHub(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), new Random(1234))
        {
            Faults = FaultPolicy.None,
        };
        hub.Partition([NodeId.New()], [NodeId.New()]);
        hub.HealPartitions();
        return hub;
    }
}
