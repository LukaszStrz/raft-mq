using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RaftMq.Transport.InMemory;

namespace RaftMq.IntegrationTests;

/// <summary>
/// The spec's public API sketch, with the InMemory transport in place of RabbitMQ.
/// </summary>
public sealed class ApiSketchTests
{
    [Fact]
    public async Task The_spec_registration_sketch_compiles_and_runs()
    {
        var directory = Path.Combine(Path.GetTempPath(), "raftmq-sketch-" + Guid.NewGuid().ToString("N"));
        var hub = new InMemoryTransportHub();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        try
        {
            builder.Services
                .AddRaftMq(o =>
                {
                    o.ClusterName = "orders";
                    o.NodeId = NodeId.FromEnvironmentOrNew(); // stable across restarts when storage persists it
                    o.Bootstrap = BootstrapMode.ExpectInitialMembers(1);
                })
                .UseInMemoryTransport(hub)
                .UseFileStorage(directory)
                .UseStateMachine<KeyValueStateMachine>();

            using var host = builder.Build();
            await host.StartAsync(TestContext.Current.CancellationToken);
            var node = host.Services.GetRequiredService<IRaftNode>();
            await HostedCluster.WaitUntilAsync(() => node.IsLeader, "the node to lead");
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
