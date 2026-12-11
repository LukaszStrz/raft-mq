using System.Net;
using System.Net.Sockets;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace RaftMq.E2ETests;

/// <summary>
/// Every E2E test class is in this one collection: they share one broker, and they run one at a time,
/// since they measure election and membership times against the spec, and the node processes of
/// parallel tests would compete for the CPU and the broker.
/// </summary>
[CollectionDefinition(Name)]
public sealed class E2EGroup : ICollectionFixture<RabbitMqBroker>
{
    public const string Name = "E2E";
}

/// <summary>
/// One <c>rabbitmq:4-management</c> container for the whole test run. Its AMQP port is bound to a
/// fixed host port chosen at start, so <see cref="RestartAsync"/> keeps <see cref="ConnectionString"/>
/// valid and the nodes can reconnect to the same address.
/// </summary>
public sealed class RabbitMqBroker : IAsyncLifetime
{
    private const int AmqpPort = 5672;

    private readonly int _hostPort = FreePort();
    private readonly RabbitMqContainer _container;

    public RabbitMqBroker()
    {
        _container = new RabbitMqBuilder("rabbitmq:4-management")
            .WithPortBinding(_hostPort, AmqpPort)
            .Build();
    }

    /// <summary>The AMQP URI the nodes connect to.</summary>
    public string ConnectionString => $"amqp://{RabbitMqBuilder.DefaultUsername}:{RabbitMqBuilder.DefaultPassword}@127.0.0.1:{_hostPort}/";

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await WaitUntilReadyAsync(TimeSpan.FromSeconds(60));
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>
    /// Stops the container, as a broker outage, and starts it again. Every connection drops, and the
    /// broker comes back without the nodes' exchanges and queues, which are not durable.
    /// </summary>
    public async Task RestartAsync(TimeSpan downtime)
    {
        await _container.StopAsync();
        await Task.Delay(downtime);
        await _container.StartAsync();
        await WaitUntilReadyAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>Waits until a client can open an AMQP connection.</summary>
    private async Task WaitUntilReadyAsync(TimeSpan timeout)
    {
        var factory = new ConnectionFactory { Uri = new Uri(ConnectionString) };
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                await using var connection = await factory.CreateConnectionAsync();
                if (connection.IsOpen)
                {
                    return;
                }
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                // Not up yet.
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"RabbitMQ did not accept a connection within {timeout}.");
            }

            await Task.Delay(250);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
