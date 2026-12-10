using RaftMq.Engine;
using RaftMq.Messages;

namespace RaftMq.Tests.Engine;

/// <summary>
/// A few state machines wired together in memory with a fixed time step, and nodes that can be cut
/// off. Messages are delivered at once, in order, and every log write is durable at once. This is
/// only enough for focused election and replication tests; the simulation in
/// <c>Simulation/</c> covers faults, crashes and the Raft invariants.
/// </summary>
internal sealed class StateMachineCluster
{
    private readonly Dictionary<NodeId, RaftStateMachine> _nodes;
    private readonly HashSet<NodeId> _isolated = [];
    private readonly Queue<(NodeId From, OutboundMessage Message)> _inFlight = new();

    public StateMachineCluster(ClusterConfiguration configuration, int seed)
    {
        var random = new Random(seed);
        _nodes = configuration.Voters.ToDictionary(
            id => id,
            id => new RaftStateMachine(
                id,
                configuration,
                EngineTestKit.Timing,
                RaftReplicationOptions.Default,
                new Random(random.Next()),
                EngineTestKit.State(),
                [],
                EngineTestKit.T0));
        Now = EngineTestKit.T0;
    }

    public DateTimeOffset Now { get; private set; }

    public TimeSpan Step { get; init; } = TimeSpan.FromMilliseconds(10);

    public RaftStateMachine this[NodeId id] => _nodes[id];

    public IEnumerable<RaftStateMachine> Nodes => _nodes.Values;

    public IEnumerable<RaftStateMachine> Leaders => _nodes.Values.Where(n => n.Role == RaftRole.Leader);

    public void Isolate(NodeId id) => _isolated.Add(id);

    public void Heal() => _isolated.Clear();

    public void RunFor(TimeSpan duration)
    {
        var end = Now + duration;
        while (Now < end)
        {
            Now += Step;
            foreach (var node in _nodes.Values)
            {
                Enqueue(node.Self, node.Step(Tick.Instance, Now));
            }

            Deliver();
        }
    }

    /// <summary>
    /// Proposes a command on <paramref name="node"/> and delivers what follows.
    /// </summary>
    public void Propose(RaftStateMachine node, byte[] payload) => Input(node, new Propose(LogEntryKind.Command, payload));

    /// <summary>
    /// Steps <paramref name="input"/> on <paramref name="node"/> and delivers what follows.
    /// </summary>
    public void Input(RaftStateMachine node, RaftInput input)
    {
        Enqueue(node.Self, node.Step(input, Now));
        Deliver();
    }

    /// <summary>
    /// Runs until exactly one node other than <paramref name="except"/> leads.
    /// </summary>
    public RaftStateMachine RunUntilLeader(TimeSpan limit, RaftStateMachine? except = null)
    {
        var end = Now + limit;
        while (Now < end)
        {
            RunFor(Step);
            if (Leaders.Where(n => n != except).SingleOrDefault() is { } leader)
            {
                return leader;
            }
        }

        throw new InvalidOperationException("No leader was elected in time.");
    }

    private void Enqueue(NodeId from, StepResult result)
    {
        foreach (var message in result.Messages)
        {
            _inFlight.Enqueue((from, message));
        }

        if (result.Log is not null)
        {
            var node = _nodes[from];
            Enqueue(from, node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), Now));
        }
    }

    private void Deliver()
    {
        while (_inFlight.TryDequeue(out var item))
        {
            var (from, message) = item;
            if (_isolated.Contains(from) || _isolated.Contains(message.To) || !_nodes.TryGetValue(message.To, out var to))
            {
                continue;
            }

            Enqueue(to.Self, to.Step(new ReceivedMessage(from, message.Term, message.Body), Now));
        }
    }
}
