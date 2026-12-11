using Microsoft.Extensions.DependencyInjection;
using RaftMq.Storage;
using RaftMq.Transport;

namespace RaftMq.Hosting;

/// <summary>
/// What the <c>Use...</c> methods of <see cref="IRaftMqBuilder"/> chose: factories the host calls
/// for every node it starts, since a node owns its transport, storage and state machine, and a node
/// that gives up its identity is replaced by a new one.
/// </summary>
internal sealed class RaftMqRegistration : IRaftMqBuilder
{
    public RaftMqRegistration(IServiceCollection services) => Services = services;

    public IServiceCollection Services { get; }

    public Func<IServiceProvider, ITransport>? TransportFactory { get; set; }

    public Func<IServiceProvider, IRaftStorage> StorageFactory { get; set; } = static _ => new InMemoryStorage();

    public Func<IServiceProvider, IStateMachine>? StateMachineFactory { get; set; }

    /// <summary>
    /// Gets or sets the file in which the host keeps the node's id (<see cref="NodeIdFile"/>), or
    /// <see langword="null"/> if the storage keeps no id. <c>UseFileStorage</c> sets it, and every
    /// other storage choice clears it.
    /// </summary>
    public string? NodeIdPath { get; set; }
}
