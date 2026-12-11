using RaftMq.Storage;
using RaftMq.Tests.Engine;
using RaftMq.Transport.InMemory;

namespace RaftMq.Tests;

public sealed class RaftNodeBuilderTests
{
    [Fact]
    public async Task Start_needs_a_transport()
    {
        var builder = new RaftNodeBuilder("c").WithBootstrap(BootstrapMode.Single).UseStateMachine(new KeyValueStateMachine());

        var start = () => builder.StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UseTransport*");
    }

    [Fact]
    public async Task Without_a_bootstrap_mode_the_node_waits_for_three_initial_members()
    {
        var builder = new RaftNodeBuilder("c").UseTransport(new InMemoryTransport(new InMemoryTransportHub())).UseStateMachine(new KeyValueStateMachine());

        await using var node = (RaftMq.Engine.RaftNode)await builder.StartAsync(TestContext.Current.CancellationToken);

        node.IsBootstrapping.Should().BeTrue();
        node.Configuration.Should().Be(ClusterConfiguration.Empty);
        node.Role.Should().Be(RaftRole.Follower);
    }

    [Fact]
    public async Task Start_needs_a_state_machine()
    {
        await using var transport = new InMemoryTransport(new InMemoryTransportHub());
        var builder = new RaftNodeBuilder("c").WithBootstrap(BootstrapMode.Single).UseTransport(transport);

        var start = () => builder.StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UseStateMachine*");
    }

    [Fact]
    public async Task Builder_starts_one_node_only()
    {
        var builder = new RaftNodeBuilder("c")
            .WithBootstrap(BootstrapMode.Single)
            .UseStateMachine(new KeyValueStateMachine())
            .UseTransport(new InMemoryTransport(new InMemoryTransportHub()));
        await using var node = await builder.StartAsync(TestContext.Current.CancellationToken);

        var again = () => builder.StartAsync(TestContext.Current.CancellationToken);

        await again.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Durable_storage_with_state_needs_the_node_id()
    {
        var storage = new GatedStorage(isDurable: true);
        await storage.SaveTermAndVoteAsync(3, null, TestContext.Current.CancellationToken);
        var transport = new InMemoryTransport(new InMemoryTransportHub());
        var builder = new RaftNodeBuilder("c").WithBootstrap(BootstrapMode.Single).UseStateMachine(new KeyValueStateMachine()).UseTransport(transport).UseStorage(storage);

        var start = () => builder.StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*WithNodeId*");
        var load = () => storage.LoadAsync(TestContext.Current.CancellationToken).AsTask();
        await load.Should().ThrowAsync<ObjectDisposedException>("the node owns the storage and disposes it when the start fails");
    }

    [Fact]
    public async Task Durable_storage_resumes_with_the_stored_configuration()
    {
        var id = NodeId.New();
        var storage = new GatedStorage(isDurable: true);
        var stored = new ClusterConfiguration([id, NodeId.New(), NodeId.New()], [], []);
        await storage.SaveConfigurationAsync(new PersistedConfiguration("inc", stored), TestContext.Current.CancellationToken);

        await using var node = await new RaftNodeBuilder("c")
            .WithNodeId(id)
            .WithBootstrap(BootstrapMode.Single)
            .UseStateMachine(new KeyValueStateMachine())
            .UseTransport(new InMemoryTransport(new InMemoryTransportHub()))
            .UseStorage(storage)
            .StartAsync(TestContext.Current.CancellationToken);

        node.Id.Should().Be(id);
        node.Configuration.Should().Be(stored, "a stored configuration wins over the bootstrap mode");
    }

    [Fact]
    public void Bootstrap_mode_names_itself()
    {
        BootstrapMode.Single.ToString().Should().Be("Single");
        BootstrapMode.ExpectInitialMembers(5).ToString().Should().Be("ExpectInitialMembers(5)");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Expect_initial_members_needs_at_least_one(int count)
    {
        var create = () => BootstrapMode.ExpectInitialMembers(count);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }
}
