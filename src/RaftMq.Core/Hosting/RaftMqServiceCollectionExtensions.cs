using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RaftMq;
using RaftMq.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers a raft-mq node in a service collection.
/// </summary>
public static class RaftMqServiceCollectionExtensions
{
    /// <summary>
    /// Registers one Raft node, run by a hosted service: the host starts the node when it starts,
    /// and, unless its storage outlives the process, leaves the cluster gracefully when it stops
    /// (<see cref="RaftMqOptions.LeaveOnShutdown"/>).
    /// Configure its transport, storage and state machine with the returned builder; a transport
    /// and a state machine are required, and the storage defaults to
    /// <see cref="RaftMq.Storage.InMemoryStorage"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The options are validated when the host starts; invalid options stop the start with an
    /// <see cref="OptionsValidationException"/> listing every problem.
    /// </para>
    /// <para>
    /// The service collection then holds <see cref="IRaftNode"/>, which always talks to the node
    /// the host runs now. When that node gives up its identity (it is removed from the cluster, its
    /// bootstrap timed out, or its cluster dissolved), it wipes its storage and stops, and the host
    /// starts a new node with a new id, a new transport, new storage on the same location and a new
    /// state machine, which joins the cluster like any new node. A node that stopped after a
    /// failure (such as a failed storage write) is not restarted: its calls fail until the
    /// application restarts. After <see cref="IRaftNode.LeaveAsync"/> is called through it, the host
    /// does not start a new node either.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets the node's options.</param>
    /// <returns>A builder to choose the node's transport, storage and state machine.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A node is already registered in <paramref name="services"/>.</exception>
    public static IRaftMqBuilder AddRaftMq(this IServiceCollection services, Action<RaftMqOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(RaftMqRegistration)))
        {
            throw new InvalidOperationException("AddRaftMq was already called on this service collection: it hosts one Raft node.");
        }

        var registration = new RaftMqRegistration(services);
        services.AddSingleton(registration);
        services.AddOptions<RaftMqOptions>().Configure(configure).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RaftMqOptions>, RaftMqOptionsValidator>());
        services.AddSingleton<RaftNodeHost>();
        services.AddSingleton<IRaftNode>(static provider => provider.GetRequiredService<RaftNodeHost>());
        services.AddSingleton<IHostedService>(static provider => provider.GetRequiredService<RaftNodeHost>());
        return registration;
    }
}
