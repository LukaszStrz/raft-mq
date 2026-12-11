using System.Diagnostics.CodeAnalysis;
using RaftMq;
using RaftMq.Hosting;
using RaftMq.Storage;
using RaftMq.Transport;
using RaftMq.Transport.InMemory;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Chooses the transport, storage and state machine of the node that
/// <see cref="RaftMqServiceCollectionExtensions.AddRaftMq"/> registers. A later call of the same
/// kind replaces an earlier one.
/// </summary>
public static class RaftMqBuilderExtensions
{
    /// <summary>
    /// Sets how the host creates the node's transport. Transport plugins build their
    /// <c>Use...</c> methods on it.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="factory">
    /// Creates a new, unstarted transport. The host calls it for every node it starts, and the node
    /// disposes the transport when it stops.
    /// </param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    public static IRaftMqBuilder UseTransport(this IRaftMqBuilder builder, Func<IServiceProvider, ITransport> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Registration(builder).TransportFactory = factory;
        return builder;
    }

    /// <summary>
    /// Runs the node over an in-process <see cref="InMemoryTransport"/>, for tests and demos.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="hub">The hub that connects the nodes, or <see langword="null"/> for <see cref="InMemoryTransportHub.Shared"/>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IRaftMqBuilder UseInMemoryTransport(this IRaftMqBuilder builder, InMemoryTransportHub? hub = null)
    {
        var shared = hub ?? InMemoryTransportHub.Shared;
        return builder.UseTransport(_ => new InMemoryTransport(shared));
    }

    /// <summary>
    /// Sets how the host creates the node's storage.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="factory">
    /// Creates the storage. The host calls it for every node it starts, and the node disposes the
    /// storage when it stops. A node that gave up its identity wiped its storage, so a factory may
    /// open the same location again.
    /// </param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    public static IRaftMqBuilder UseStorage(this IRaftMqBuilder builder, Func<IServiceProvider, IRaftStorage> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var registration = Registration(builder);
        registration.StorageFactory = factory;
        registration.NodeIdPath = null;
        return builder;
    }

    /// <summary>
    /// Keeps the node's term, vote and log in memory (the default). The node forgets them when the
    /// process stops, so leave <see cref="RaftMqOptions.NodeId"/> unset: the node must rejoin as a
    /// new node on every start.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IRaftMqBuilder UseInMemoryStorage(this IRaftMqBuilder builder) =>
        builder.UseStorage(static _ => new InMemoryStorage());

    /// <summary>
    /// Keeps the node's term, vote, log and snapshots in files in <paramref name="directory"/>, which
    /// belongs to this node alone. The host also keeps the node's id there, in a file named
    /// <c>node-id</c>, so that a restarted process resumes as the same node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On the first start the node takes <see cref="RaftMqOptions.NodeId"/>, or a new id if that is
    /// unset, and the host stores it. On later starts the stored id wins over
    /// <see cref="RaftMqOptions.NodeId"/>: when the node gives up its identity (it is removed, its
    /// bootstrap timed out, or its cluster dissolved) the host stores the new node's id before
    /// starting it, so the next process resumes as that node and not as the one the cluster
    /// removed.
    /// </para>
    /// <para>
    /// Delete the whole directory, never only the <c>node-id</c> file, to make the node start
    /// over as a new node.
    /// </para>
    /// </remarks>
    /// <param name="builder">The builder.</param>
    /// <param name="directory">The directory. It is created if it does not exist.</param>
    /// <param name="configure">Sets the storage's options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="directory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="directory"/> is empty.</exception>
    public static IRaftMqBuilder UseFileStorage(this IRaftMqBuilder builder, string directory, Action<FileStorageOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var options = new FileStorageOptions();
        configure?.Invoke(options);
        options.Validate();
        builder.UseStorage(_ => new FileStorage(directory, options));
        Registration(builder).NodeIdPath = Path.Combine(directory, NodeIdFile.FileName);
        return builder;
    }

    /// <summary>
    /// Sets the state machine the node applies committed commands to. The host creates a new
    /// <typeparamref name="TStateMachine"/> for every node it starts, with its constructor arguments
    /// taken from the service provider, and disposes it once that node has stopped. Read the current
    /// one through <see cref="IStateMachineAccessor{TStateMachine}"/>.
    /// </summary>
    /// <typeparam name="TStateMachine">The state machine type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IRaftMqBuilder UseStateMachine<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStateMachine>(this IRaftMqBuilder builder)
        where TStateMachine : class, IStateMachine =>
        builder.UseStateMachine(static provider => ActivatorUtilities.CreateInstance<TStateMachine>(provider));

    /// <summary>
    /// Sets how the host creates the state machine the node applies committed commands to. The
    /// host calls <paramref name="factory"/> for every node it starts, and disposes the state machine
    /// once that node has stopped. Read the current one through
    /// <see cref="IStateMachineAccessor{TStateMachine}"/>.
    /// </summary>
    /// <typeparam name="TStateMachine">The state machine type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <param name="factory">
    /// Creates a new state machine with empty state: a new node rebuilds its state from the
    /// cluster's log and snapshots.
    /// </param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    public static IRaftMqBuilder UseStateMachine<TStateMachine>(this IRaftMqBuilder builder, Func<IServiceProvider, TStateMachine> factory)
        where TStateMachine : class, IStateMachine
    {
        ArgumentNullException.ThrowIfNull(factory);
        var registration = Registration(builder);
        registration.StateMachineFactory = factory;
        registration.Services.AddSingleton<IStateMachineAccessor<TStateMachine>>(
            static provider => new StateMachineAccessor<TStateMachine>(provider.GetRequiredService<RaftNodeHost>()));
        return builder;
    }

    private static RaftMqRegistration Registration(IRaftMqBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder as RaftMqRegistration
            ?? builder.Services
                .Select(static descriptor => descriptor.IsKeyedService ? null : descriptor.ImplementationInstance)
                .OfType<RaftMqRegistration>()
                .FirstOrDefault()
            ?? throw new InvalidOperationException("No Raft node is registered in the builder's services. Call AddRaftMq first.");
    }
}
