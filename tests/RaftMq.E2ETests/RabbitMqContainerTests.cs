using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace RaftMq.E2ETests;

[Trait("Category", "E2E")]
public sealed class RabbitMqContainerTests : IAsyncLifetime
{
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-management").Build();

    public async ValueTask InitializeAsync() => await _rabbitMq.StartAsync();

    public async ValueTask DisposeAsync() => await _rabbitMq.DisposeAsync();

    [Fact]
    public async Task Can_connect_to_RabbitMQ_container()
    {
        var factory = new ConnectionFactory { Uri = new Uri(_rabbitMq.GetConnectionString()) };

        await using var connection = await factory.CreateConnectionAsync(TestContext.Current.CancellationToken);

        Assert.True(connection.IsOpen);
    }
}
