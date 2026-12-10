using RaftMq.Engine;
using RaftMq.Messages;

namespace RaftMq.Tests.Engine;

/// <summary>
/// A few state machines wired together in memory with a fixed time step, and nodes that can be cut
/// off. Messages are delivered at once, in order. This is only enough to test election behaviour
/// across nodes; the simulation harness of T13 replaces it.
/// </summary>
/// <remarks>
/// Followers do not answer AppendEntries until log replication (T10) exists, so the cluster answers
/// every AppendEntries that a node accepts with an empty AppendEntriesResult in its name. That is
/// what keeps a leader's CheckQuorum satisfied.
/// </remarks>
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
            id => new RaftStateMachine(id, configuration, EngineTestKit.Timing, new Random(random.Next()), EngineTestKit.State(), EngineTestKit.T0));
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

    public RaftStateMachine RunUntilLeader(TimeSpan limit)
    {
        var end = Now + limit;
        while (Now < end)
        {
            RunFor(Step);
            if (Leaders.SingleOrDefault() is { } leader)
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

            if (message.Body is AppendEntries && to.Leader == from && to.CurrentTerm == message.Term)
            {
                var ack = new AppendEntriesResult(Success: true, MatchIndex: 0, ConflictIndex: 0, ConflictTerm: 0);
                _inFlight.Enqueue((to.Self, new OutboundMessage(from, to.CurrentTerm, ack)));
            }
        }
    }
}
