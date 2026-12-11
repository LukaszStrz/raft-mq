using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RaftMq.Hosting;
using RaftMq.Transport.InMemory;

namespace RaftMq.IntegrationTests;

public sealed class OptionsValidationTests
{
    [Fact]
    public async Task Invalid_options_fail_the_start_and_name_every_problem()
    {
        using var host = Build(options =>
        {
            options.ClusterName = string.Empty;
            options.ElectionTimeoutMin = TimeSpan.FromSeconds(2);
            options.ElectionTimeoutMax = TimeSpan.FromSeconds(1);
            options.HeartbeatInterval = TimeSpan.FromSeconds(3);
            options.StaleNodeTimeout = TimeSpan.FromSeconds(1);
            options.ProposalRetryWindow = TimeSpan.FromHours(2);
            options.MaxBatchBytes = 10;
        });

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        var error = (await start.Should().ThrowAsync<OptionsValidationException>()).Which;
        error.Failures.Should().HaveCount(6);
        error.Message.Should()
            .Contain(nameof(RaftMqOptions.ClusterName))
            .And.Contain(nameof(RaftMqOptions.ElectionTimeoutMax))
            .And.Contain(nameof(RaftMqOptions.HeartbeatInterval))
            .And.Contain(nameof(RaftMqOptions.StaleNodeTimeout))
            .And.Contain(nameof(RaftMqOptions.ProposalRetryWindow))
            .And.Contain(nameof(RaftMqOptions.MaxBatchBytes));
    }

    [Fact]
    public void Default_options_are_valid()
    {
        var options = new RaftMqOptions { ClusterName = "c" };

        new RaftMqOptionsValidatorProbe().Validate(options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task Metadata_over_the_limits_fails_the_start()
    {
        using var host = Build(options =>
        {
            for (var i = 0; i < 65; i++)
            {
                options.Metadata[$"k{i}"] = "v";
            }
        });

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<OptionsValidationException>()).Which.Message.Should().Contain(nameof(RaftMqOptions.Metadata));
    }

    [Fact]
    public async Task A_batch_larger_than_the_transport_message_fails_the_start()
    {
        var hub = new InMemoryTransportHub(maxMessageSize: 64 * 1024, inboxCapacity: 64);
        using var host = Build(options => options.MaxBatchBytes = 128 * 1024, raft => raft.UseInMemoryTransport(hub));

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(nameof(RaftMqOptions.MaxBatchBytes));
    }

    [Fact]
    public async Task A_snapshot_chunk_larger_than_the_transport_message_fails_the_start()
    {
        var hub = new InMemoryTransportHub(maxMessageSize: 64 * 1024, inboxCapacity: 64);
        using var host = Build(
            options =>
            {
                options.MaxBatchBytes = 16 * 1024;
                options.SnapshotChunkBytes = 60 * 1024;
            },
            raft => raft.UseInMemoryTransport(hub));

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(nameof(RaftMqOptions.SnapshotChunkBytes));
    }

    [Fact]
    public async Task A_node_without_a_transport_fails_the_start()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddRaftMq(options => options.ClusterName = "c").UseStateMachine<KeyValueStateMachine>();
        using var host = builder.Build();

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("transport");
    }

    [Fact]
    public async Task A_node_without_a_state_machine_fails_the_start()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddRaftMq(options => options.ClusterName = "c").UseInMemoryTransport(new InMemoryTransportHub());
        using var host = builder.Build();

        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("state machine");
    }

    [Fact]
    public void Adding_a_second_node_to_one_service_collection_throws()
    {
        var services = new ServiceCollection();
        services.AddRaftMq(options => options.ClusterName = "c");

        var again = () => services.AddRaftMq(options => options.ClusterName = "c");

        again.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Calls_on_the_hosted_node_before_the_host_starts_throw()
    {
        using var host = Build(_ => { });

        var read = () => host.Services.GetRequiredService<IRaftNode>().Id;

        read.Should().Throw<InvalidOperationException>().WithMessage("*not started*");
    }

    private static IHost Build(Action<RaftMqOptions> configure, Action<IRaftMqBuilder>? build = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var raft = builder.Services
            .AddRaftMq(options =>
            {
                options.ClusterName = "validation";
                options.Bootstrap = BootstrapMode.Single;
                configure(options);
            })
            .UseInMemoryTransport(new InMemoryTransportHub())
            .UseStateMachine<KeyValueStateMachine>();
        build?.Invoke(raft);
        return builder.Build();
    }

    /// <summary>
    /// Resolves the registered validator, so the test checks the one the host uses.
    /// </summary>
    private sealed class RaftMqOptionsValidatorProbe
    {
        private readonly IValidateOptions<RaftMqOptions> _validator;

        public RaftMqOptionsValidatorProbe()
        {
            var services = new ServiceCollection();
            services.AddRaftMq(_ => { });
            _validator = services.BuildServiceProvider().GetServices<IValidateOptions<RaftMqOptions>>().Single();
        }

        public ValidateOptionsResult Validate(RaftMqOptions options) => _validator.Validate(Options.DefaultName, options);
    }
}
