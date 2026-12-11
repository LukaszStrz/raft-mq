using Microsoft.Extensions.DependencyInjection;

namespace RaftMq.Hosting;

/// <summary>
/// Configures the node that <see cref="Microsoft.Extensions.DependencyInjection.RaftMqServiceCollectionExtensions.AddRaftMq"/> registers:
/// its transport, storage and state machine. Transport plugins add their own <c>Use...</c>
/// extension methods to it, built on <see cref="Microsoft.Extensions.DependencyInjection.RaftMqBuilderExtensions.UseTransport"/>.
/// </summary>
public interface IRaftMqBuilder
{
    /// <summary>
    /// Gets the service collection the node is registered in.
    /// </summary>
    IServiceCollection Services { get; }
}
