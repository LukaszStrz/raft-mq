using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RaftMq.Hosting;

namespace RaftMq.Transport.RabbitMQ.Tests;

public sealed class UseRabbitMqTests
{
    [Fact]
    public async Task A_hosted_node_runs_over_the_broker()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services
            .AddRaftMq(o =>
            {
                o.ClusterName = "hosted-" + Guid.NewGuid().ToString("N")[..8];
                o.Bootstrap = BootstrapMode.Single;
            })
            .UseRabbitMq(r => r.ConnectionString = RabbitMqTestBroker.ConnectionString)
            .UseStateMachine<KeyValueStateMachine>();
        using var host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        var node = host.Services.GetRequiredService<IRaftNode>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!node.IsLeader && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await node.ProposeAsync(KeyValueStateMachine.SetCommand("k", "v"u8), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        host.Services.GetRequiredService<IStateMachineAccessor<KeyValueStateMachine>>().Current.Count.Should().Be(1);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Invalid_broker_settings_fail_the_start()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services
            .AddRaftMq(o => o.ClusterName = "invalid")
            .UseRabbitMq(r => r.MaxMessageSize = 0)
            .UseStateMachine<KeyValueStateMachine>();
        using var host = builder.Build();

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain(nameof(RabbitMqTransportOptions.MaxMessageSize));
    }
}
