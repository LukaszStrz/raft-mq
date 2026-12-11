namespace RaftMq.Hosting;

/// <summary>
/// Gives the state machine of the node the host runs now. The host creates a new state machine for
/// every node it starts (a node that gives up its identity is replaced by a new one that rebuilds
/// its state from the cluster), so do not keep the instance: read <see cref="Current"/> each time.
/// </summary>
/// <typeparam name="TStateMachine">The state machine type given to
/// <see cref="Microsoft.Extensions.DependencyInjection.RaftMqBuilderExtensions.UseStateMachine{TStateMachine}(IRaftMqBuilder)"/>.</typeparam>
public interface IStateMachineAccessor<out TStateMachine>
    where TStateMachine : class, IStateMachine
{
    /// <summary>
    /// Gets the state machine of the current node.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host has not started a node yet.</exception>
    TStateMachine Current { get; }
}
