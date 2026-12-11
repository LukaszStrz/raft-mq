namespace RaftMq.Engine;

/// <content>
/// Stale member removal. With <see cref="RaftReplicationOptions.AutoMembership"/> the leader
/// tracks when it last heard from each member (a discovery heartbeat, <see cref="NodeHeard"/>, or
/// any Raft answer of its term). A voter silent for <see cref="RaftTimingOptions.StaleNodeTimeout"/>
/// is demoted to learner, and a learner silent for that long is removed. Demoting first means a
/// node that comes back soon is promoted again without a snapshot. Demotion never takes the voter
/// count below <see cref="RaftReplicationOptions.MinVoters"/>: a stale voter the floor keeps stays
/// a voter and the leader reports itself <see cref="IsDegraded"/>. A new leader
/// starts every member's clock at the moment it first checks it, so every member gets a full
/// timeout after a leader change.
/// </content>
internal sealed partial class RaftStateMachine
{
    // When the leader last heard from each member, or when that member's clock started: the
    // leader's first check after it took over or the node became a member, or its demotion.
    private readonly Dictionary<NodeId, DateTimeOffset> _lastSeen = [];

    /// <summary>
    /// Gets whether this node leads with automatic membership and keeps a voter that has been
    /// silent for <see cref="RaftTimingOptions.StaleNodeTimeout"/>, because demoting it would take
    /// the voter count below <see cref="RaftReplicationOptions.MinVoters"/>.
    /// </summary>
    public bool IsDegraded { get; private set; }

    /// <summary>
    /// Records that the leader heard from <paramref name="node"/>, if it is a member.
    /// </summary>
    private void RecordSeen(NodeId node, DateTimeOffset now)
    {
        if (Role == RaftRole.Leader && node != Self && Configuration.IsMember(node))
        {
            _lastSeen[node] = now;
        }
    }

    /// <summary>
    /// Forgets the last-seen times, when the node stops leading.
    /// </summary>
    private void ResetLastSeen()
    {
        _lastSeen.Clear();
        IsDegraded = false;
    }

    /// <summary>
    /// Demotes the first stale voter that the floor allows, or else removes the first stale
    /// learner, if the leader may change the configuration now. Members are taken in
    /// <see cref="NodeId"/> order. Also updates <see cref="IsDegraded"/>.
    /// </summary>
    private void CheckStaleMembers(DateTimeOffset now)
    {
        if (Role != RaftRole.Leader || !_replication.AutoMembership)
        {
            IsDegraded = false;
            return;
        }

        var current = Configuration;
        foreach (var node in _lastSeen.Keys.Where(n => !current.IsMember(n)).ToList())
        {
            _lastSeen.Remove(node);
        }

        var staleVoters = Stale(current.Voters, now);
        var staleLearners = Stale(current.Learners, now);
        var canDemote = current.Voters.Count > _replication.MinVoters;
        IsDegraded = staleVoters.Count > 0 && !canDemote;
        if (!CanChangeConfiguration)
        {
            return;
        }

        if (staleVoters.Count > 0 && canDemote)
        {
            var node = staleVoters[0];

            // Its clock starts again, so it gets a full timeout as a learner, and it is promoted
            // again once it answers and has caught up.
            _lastSeen[node] = now;
            _promotions[node] = null;
            AppendConfiguration(new ClusterConfiguration(current.Voters.Remove(node), current.Learners.Add(node), current.Tombstones), now);
            return;
        }

        if (staleLearners.Count > 0)
        {
            var node = staleLearners[0];
            _promotions.Remove(node);
            AppendConfiguration(new ClusterConfiguration(current.Voters, current.Learners.Remove(node), current.Tombstones.Add(node)), now);
        }
    }

    /// <summary>
    /// Gets the members of <paramref name="members"/> other than this node that have been silent for
    /// <see cref="RaftTimingOptions.StaleNodeTimeout"/>, starting the clock of any member not
    /// tracked yet.
    /// </summary>
    private List<NodeId> Stale(IEnumerable<NodeId> members, DateTimeOffset now)
    {
        var stale = new List<NodeId>();
        foreach (var member in members)
        {
            if (member == Self)
            {
                continue;
            }

            if (!_lastSeen.TryGetValue(member, out var seen))
            {
                _lastSeen[member] = now;
            }
            else if (now - seen >= _timing.StaleNodeTimeout)
            {
                stale.Add(member);
            }
        }

        return stale;
    }
}
