namespace RaftMq.Hosting;

internal sealed class StateMachineAccessor<TStateMachine>(RaftNodeHost host) : IStateMachineAccessor<TStateMachine>
    where TStateMachine : class, IStateMachine
{
    public TStateMachine Current => host.CurrentStateMachine as TStateMachine
        ?? throw new InvalidOperationException($"The node's state machine is a {host.CurrentStateMachine.GetType().Name}, not a {typeof(TStateMachine).Name}.");
}
