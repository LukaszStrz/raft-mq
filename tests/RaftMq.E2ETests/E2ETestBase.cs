namespace RaftMq.E2ETests;

/// <summary>Shared setup: the broker and the test's output.</summary>
[Trait("Category", "E2E")]
public abstract class E2ETestBase(RabbitMqBroker broker)
{
    protected RabbitMqBroker Broker { get; } = broker;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal TestCluster NewCluster(string prefix) => new(Broker, prefix, TestContext.Current.TestOutputHelper);
}
