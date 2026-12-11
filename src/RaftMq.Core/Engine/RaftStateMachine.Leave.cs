using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Graceful leave. A leaving node that leads first hands leadership to another voter
/// (<see cref="TransferLeadership"/>); if the transfer does not finish, it removes itself, keeps
/// leading until that entry commits, and steps down. A leaving node that does not lead is removed
/// by the leader, which hears its <see cref="Leave"/> broadcasts (<see cref="LeaveHeard"/>). Either
/// way the removal tombstones the id, and once it commits the node learns of it and is
/// <see cref="IsRemoved"/>.
/// </content>
internal sealed partial class RaftStateMachine
{
    // The nodes that asked this leader to remove them, with when it last heard them ask, in id
    // order so that a run replays.
    private readonly SortedDictionary<NodeId, DateTimeOffset> _leavers = [];

    // Whether this leader already tried to hand leadership over since it was elected.
    private bool _leaveTransferTried;

    /// <summary>
    /// Gets how long after it last heard a node ask to leave the leader still removes it: two
    /// discovery heartbeat intervals and a half, so one lost <see cref="Leave"/> does not drop it.
    /// </summary>
    private TimeSpan LeaverExpiry => _timing.DiscoveryHeartbeatInterval * 2.5;

    /// <summary>
    /// Gets whether this node is leaving the cluster: it was stepped with <see cref="StartLeave"/>
    /// and not with <see cref="StopLeave"/> since.
    /// </summary>
    public bool IsLeaving { get; private set; }

    private void HandleStartLeave(DateTimeOffset now)
    {
        IsLeaving = true;
        ContinueLeaving(now);
    }

    /// <summary>
    /// Moves a leaving leader on: it hands leadership to the most up-to-date voter once per term it
    /// leads; if it still leads after that transfer ended, it removes itself as soon as it may
    /// change the configuration. A leader that is the only voter waits until another voter joins.
    /// </summary>
    private void ContinueLeaving(DateTimeOffset now)
    {
        if (!IsLeaving || Role != RaftRole.Leader || _transferTarget is not null || !Configuration.IsMember(Self))
        {
            return;
        }

        if (!_leaveTransferTried)
        {
            _leaveTransferTried = true;
            HandleTransferLeadership(new TransferLeadership(null), now);
            if (_transferTarget is not null)
            {
                return;
            }
        }

        var current = Configuration;
        if (CanChangeConfiguration && current.Voters.Any(v => v != Self))
        {
            _promotions.Remove(Self);
            AppendConfiguration(new ClusterConfiguration(current.Voters.Remove(Self), current.Learners.Remove(Self), current.Tombstones.Add(Self)), now);
        }
    }

    /// <summary>
    /// The leader heard that <paramref name="heard"/>'s node leaves: it remembers the node and
    /// removes it as soon as it may change the configuration. A node whose removal committed is
    /// told again with <see cref="Removed"/>, in case the first one was lost.
    /// </summary>
    private void HandleLeaveHeard(LeaveHeard heard, DateTimeOffset now)
    {
        var node = heard.Node;
        if (Role != RaftRole.Leader || node == Self || AnswerTombstoned(node))
        {
            return;
        }

        _leavers[node] = now;
        RemoveLeavers(now);
    }

    /// <summary>
    /// Removes the first node that asked to leave and is not removed yet, if the leader may change
    /// the configuration now. A node that is not a member is still tombstoned, so that automatic
    /// membership never adds it back. Leavers whose removal is already in the log are forgotten:
    /// once it commits, they are told. So is a leaver not heard for <see cref="LeaverExpiry"/>: a
    /// leaving node repeats its request with every discovery heartbeat, so its silence means it
    /// gave up leaving (or crashed), and must not be removed later.
    /// </summary>
    private void RemoveLeavers(DateTimeOffset now)
    {
        if (Role != RaftRole.Leader || _leavers.Count == 0)
        {
            return;
        }

        var current = Configuration;
        foreach (var (leaver, heard) in _leavers.ToList())
        {
            if (current.IsTombstoned(leaver) || now - heard > LeaverExpiry)
            {
                _leavers.Remove(leaver);
            }
        }

        if (_leavers.Count == 0 || !CanChangeConfiguration)
        {
            return;
        }

        var node = _leavers.First().Key;
        _leavers.Remove(node);
        _promotions.Remove(node);
        AppendConfiguration(new ClusterConfiguration(current.Voters.Remove(node), current.Learners.Remove(node), current.Tombstones.Add(node)), now);
    }
}
