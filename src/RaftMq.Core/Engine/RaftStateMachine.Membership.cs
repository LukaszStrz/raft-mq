using RaftMq.Messages;

namespace RaftMq.Engine;

/// <content>
/// Single-server membership changes (dissertation §4.1, §4.2.2). A configuration entry takes
/// effect on every node as soon as it is appended to that node's log, committed or not, and is
/// undone if the entry is truncated. The leader appends one only when the previous one is
/// committed and it has committed an entry of its own term (the no-op it appends on election),
/// and each entry adds or removes one voter or learner. Learners receive the log but do not vote
/// and do not count toward any majority. A new node joins as a learner and the leader promotes it
/// once its match index has stayed within <see cref="RaftReplicationOptions.PromotionLag"/> of the
/// commit index for a whole <see cref="RaftTimingOptions.ElectionTimeoutMax"/>. With
/// <see cref="RaftReplicationOptions.AutoMembership"/> the leader does this on its own for every
/// node it hears on the control channel (<see cref="NodeHeard"/>). A leader that
/// removes or demotes itself keeps leading, without counting itself toward majorities, until that
/// entry commits, and then steps down.
/// <para>
/// A removed id is tombstoned in the configuration and never added back. Once its removal commits,
/// the leader sends it <see cref="Removed"/>, and every node answers a later message from it with
/// <see cref="Removed"/> instead of handling it. A node that gets <see cref="Removed"/>, or learns
/// that its own removal committed, is <see cref="IsRemoved"/>: it never acts again, and the node
/// runtime wipes its storage.
/// </para>
/// </content>
internal sealed partial class RaftStateMachine
{
    // The configuration entries the log holds after its base, in index order; the configuration as
    // of the base (the snapshot's, or the initial one) is kept apart.
    private readonly List<(long Index, ClusterConfiguration Configuration)> _configurationEntries = [];

    // The learners the leader promotes once they have caught up, with when they were first seen caught up.
    private readonly Dictionary<NodeId, DateTimeOffset?> _promotions = [];
    private ClusterConfiguration _baseConfiguration = ClusterConfiguration.Empty;

    /// <summary>
    /// Gets the configuration in effect: that of the last configuration entry in the log, committed
    /// or not, or else the snapshot's or the initial one.
    /// </summary>
    public ClusterConfiguration Configuration { get; private set; } = ClusterConfiguration.Empty;

    /// <summary>
    /// Gets the configuration of the last configuration entry at or below the commit index, or
    /// else the snapshot's or the initial one.
    /// </summary>
    public ClusterConfiguration CommittedConfiguration => ConfigurationAt(CommitIndex);

    /// <summary>
    /// Gets whether the log holds a configuration entry that is not committed yet.
    /// </summary>
    public bool HasUncommittedConfiguration => _configurationEntries.Count > 0 && _configurationEntries[^1].Index > CommitIndex;

    /// <summary>
    /// Gets how the leader answered the last <see cref="ChangeMembership"/> it was stepped with.
    /// </summary>
    public MembershipOutcome? LastMembershipOutcome { get; private set; }

    /// <summary>
    /// Gets whether this node was removed from the cluster: it got <see cref="Removed"/>, or its
    /// committed configuration tombstones it. A removed node ignores every input from then on.
    /// </summary>
    public bool IsRemoved { get; private set; }

    /// <summary>
    /// Gets the learners the leader will promote once they have caught up.
    /// </summary>
    internal IReadOnlyCollection<NodeId> PendingPromotions => _promotions.Keys;

    /// <summary>
    /// Gets the configuration as of <paramref name="index"/>: that of the last configuration entry
    /// at or below it, or the base configuration for an index at or below the log's base.
    /// </summary>
    public ClusterConfiguration ConfigurationAt(long index)
    {
        for (var i = _configurationEntries.Count - 1; i >= 0; i--)
        {
            if (_configurationEntries[i].Index <= index)
            {
                return _configurationEntries[i].Configuration;
            }
        }

        return _baseConfiguration;
    }

    /// <summary>
    /// Sets the configurations from the base configuration and the stored log.
    /// </summary>
    private void LoadConfigurations(ClusterConfiguration baseConfiguration)
    {
        _baseConfiguration = baseConfiguration;
        for (var index = _log.FirstIndex; index <= _log.LastIndex; index++)
        {
            var entry = _log[index];
            if (entry.Kind == LogEntryKind.Configuration)
            {
                _configurationEntries.Add((index, ConfigurationPayload.Decode(entry.Payload.Span)));
            }
            else if (entry.Kind == LogEntryKind.Dissolve)
            {
                _dissolveEntries.Add(index);
            }
        }

        Configuration = ConfigurationAt(_log.LastIndex);
    }

    /// <summary>
    /// Sets the first configuration of a node that discovered with none: it becomes the base its
    /// log starts from, and the election timeout starts again from now.
    /// </summary>
    private void HandleInitializeConfiguration(InitializeConfiguration initialize, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(initialize.Configuration);
        if (!_baseConfiguration.Equals(ClusterConfiguration.Empty) || _configurationEntries.Count > 0
            || _log.LastIndex > 0 || _snapshot is not null)
        {
            throw new InvalidOperationException("The node already has a configuration.");
        }

        _baseConfiguration = initialize.Configuration;
        SetConfiguration(initialize.Configuration);
        Role = FollowerRole;
        ResetElectionDeadline(now);
    }

    /// <summary>
    /// Records an entry just appended to the log: a configuration entry takes effect at once.
    /// </summary>
    private void OnEntryAppended(LogEntry entry)
    {
        if (entry.Kind == LogEntryKind.Configuration)
        {
            _configurationEntries.Add((entry.Index, ConfigurationPayload.Decode(entry.Payload.Span)));
            SetConfiguration(_configurationEntries[^1].Configuration);
        }
        else if (entry.Kind == LogEntryKind.Dissolve)
        {
            _dissolveEntries.Add(entry.Index);
        }
    }

    /// <summary>
    /// Undoes the configuration entries from <paramref name="index"/> on, which the log just dropped.
    /// </summary>
    private void OnLogTruncated(long index)
    {
        _dissolveEntries.RemoveAll(at => at >= index);
        var removed = _configurationEntries.RemoveAll(c => c.Index >= index);
        if (removed > 0)
        {
            SetConfiguration(ConfigurationAt(_log.LastIndex));
        }
    }

    /// <summary>
    /// Moves the base configuration to the new log base, after compaction or a snapshot install.
    /// </summary>
    /// <param name="baseConfiguration">The configuration as of the new base.</param>
    private void OnLogRebased(ClusterConfiguration baseConfiguration)
    {
        _baseConfiguration = baseConfiguration;
        _configurationEntries.RemoveAll(c => c.Index <= _log.BaseIndex);
        _dissolveEntries.RemoveAll(at => at <= _log.BaseIndex);
        SetConfiguration(ConfigurationAt(_log.LastIndex));
    }

    private void SetConfiguration(ClusterConfiguration configuration)
    {
        if (configuration.Equals(Configuration))
        {
            return;
        }

        Configuration = configuration;
        if (Role == RaftRole.Leader)
        {
            TrackMembers();
        }
        else if (Role is RaftRole.Follower or RaftRole.Learner || !CanCampaign)
        {
            Role = FollowerRole;
            _votesGranted.Clear();
            _preVotesGranted.Clear();
        }
    }

    /// <summary>
    /// Gives the leader a progress for every member it did not track yet, probed from just past its
    /// log, and drops what it tracked for nodes that are no longer members.
    /// </summary>
    private void TrackMembers()
    {
        foreach (var member in Configuration.Voters.Union(Configuration.Learners))
        {
            if (member != Self && !_progress.ContainsKey(member))
            {
                _progress[member] = new FollowerProgress(_log.LastIndex + 1);
            }
        }

        foreach (var member in _progress.Keys.Where(m => !Configuration.IsMember(m)).ToList())
        {
            _progress.Remove(member);
            _followerContacts.Remove(member);
            _readRoundAcks.Remove(member);
            _lastSeen.Remove(member);
        }

        foreach (var node in _promotions.Keys.Where(n => !Configuration.IsLearner(n)).ToList())
        {
            _promotions.Remove(node);
        }
    }

    private void HandleChangeMembership(ChangeMembership change, DateTimeOffset now)
    {
        LastMembershipOutcome = DecideMembershipChange(change, now);
        if (LastMembershipOutcome == MembershipOutcome.Accepted)
        {
            CheckPromotions(now);
        }
    }

    /// <summary>
    /// The leader heard a discovery message from <paramref name="heard"/>'s node: it answers a node
    /// whose removal committed with <see cref="Removed"/> and, with automatic membership, records
    /// that it heard a member (for stale removal), adds an
    /// unknown node as a learner and promotes a learner once it has caught up. A node it cannot add
    /// now, because another change is not committed yet, is added on one of its next heartbeats.
    /// </summary>
    private void HandleNodeHeard(NodeHeard heard, DateTimeOffset now)
    {
        var node = heard.Node;
        if (Role != RaftRole.Leader || node == Self || AnswerTombstoned(node) || !_replication.AutoMembership)
        {
            return;
        }

        var current = Configuration;
        RecordSeen(node, now);
        if (current.IsVoter(node) || current.IsTombstoned(node) || _leavers.ContainsKey(node))
        {
            return;
        }

        if (current.IsLearner(node))
        {
            // A learner left by an earlier leader, or added by hand: promote it once it has caught up.
            _promotions.TryAdd(node, null);
            return;
        }

        if (CanChangeConfiguration)
        {
            _promotions[node] = null;
            AppendConfiguration(new ClusterConfiguration(current.Voters, current.Learners.Add(node), current.Tombstones), now);
        }
    }

    private MembershipOutcome DecideMembershipChange(ChangeMembership change, DateTimeOffset now)
    {
        if (Role != RaftRole.Leader)
        {
            return MembershipOutcome.NotLeader;
        }

        var node = change.Node;
        var current = Configuration;
        if (change.Action == MembershipAction.AddVoter)
        {
            if (current.IsVoter(node))
            {
                return MembershipOutcome.Accepted;
            }

            if (current.IsTombstoned(node))
            {
                return MembershipOutcome.Tombstoned;
            }

            if (current.IsLearner(node))
            {
                _promotions.TryAdd(node, null);
                return MembershipOutcome.Accepted;
            }

            if (!CanChangeConfiguration)
            {
                return MembershipOutcome.ChangeInProgress;
            }

            _promotions[node] = null;
            AppendConfiguration(new ClusterConfiguration(current.Voters, current.Learners.Add(node), current.Tombstones), now);
            return MembershipOutcome.Accepted;
        }

        if (!current.IsMember(node))
        {
            return MembershipOutcome.Accepted;
        }

        if (current.Voters.Count == 1 && current.IsVoter(node))
        {
            return MembershipOutcome.LastVoter;
        }

        if (!CanChangeConfiguration)
        {
            return MembershipOutcome.ChangeInProgress;
        }

        _promotions.Remove(node);
        AppendConfiguration(new ClusterConfiguration(current.Voters.Remove(node), current.Learners.Remove(node), current.Tombstones.Add(node)), now);
        return MembershipOutcome.Accepted;
    }

    /// <summary>
    /// Gets whether this node may start elections: it is a voter of the configuration in effect,
    /// or that configuration's entry is not known to be committed and is the one that removed or
    /// demoted this node from voter. Without the second case, a leader that removed itself and
    /// stepped down before its entry reached the other voters would deadlock the cluster: it would
    /// no longer campaign, and its log, longer than theirs, would refuse them its vote. Votes are
    /// counted among the voters of the configuration in effect, as always, so this does not affect
    /// safety.
    /// </summary>
    private bool CanCampaign =>
        Configuration.IsVoter(Self)
        || (HasUncommittedConfiguration && ConfigurationAt(_configurationEntries[^1].Index - 1).IsVoter(Self));

    /// <summary>
    /// Gets whether the leader may append a configuration entry now: the previous one is committed,
    /// an entry of its own term is committed (dissertation §4.1, the fix for the bug in single-server
    /// changes), and it is not handing over leadership.
    /// </summary>
    private bool CanChangeConfiguration =>
        Role == RaftRole.Leader
        && _transferTarget is null
        && !HasUncommittedConfiguration
        && _log.TermAt(CommitIndex) == CurrentTerm;

    private void AppendConfiguration(ClusterConfiguration next, DateTimeOffset now)
    {
        AppendAsLeader(LogEntryKind.Configuration, ConfigurationPayload.Encode(next), now);
        foreach (var (member, progress) in _progress)
        {
            SendAppend(member, progress);
        }
    }

    /// <summary>
    /// Promotes the first learner that has caught up and stayed caught up for a whole
    /// <see cref="RaftTimingOptions.ElectionTimeoutMax"/>, if the leader may change the
    /// configuration. A learner is caught up while it answers, its log matches the leader's, and its
    /// match index is within <see cref="RaftReplicationOptions.PromotionLag"/> of the commit index.
    /// </summary>
    private void CheckPromotions(DateTimeOffset now)
    {
        if (Role != RaftRole.Leader || _promotions.Count == 0)
        {
            return;
        }

        foreach (var node in _promotions.Keys.ToList())
        {
            var progress = _progress[node];
            var caughtUp = progress is { Probing: false, Snapshot: null }
                && progress.MatchIndex + _replication.PromotionLag >= CommitIndex
                && _followerContacts.TryGetValue(node, out var contact)
                && now - contact < _timing.ElectionTimeoutMin;
            if (!caughtUp)
            {
                _promotions[node] = null;
                continue;
            }

            var since = _promotions[node] ?? now;
            _promotions[node] = since;
            if (now - since >= _timing.ElectionTimeoutMax && CanChangeConfiguration)
            {
                var current = Configuration;
                _promotions.Remove(node);
                AppendConfiguration(new ClusterConfiguration(current.Voters.Add(node), current.Learners.Remove(node), current.Tombstones), now);
                return;
            }
        }
    }

    /// <summary>
    /// §4.2.2: a leader that is not a voter of its committed configuration steps down. Until then it
    /// managed the cluster without counting itself toward majorities.
    /// </summary>
    private void StepDownIfRemoved(DateTimeOffset now)
    {
        if (Role == RaftRole.Leader && !Configuration.IsVoter(Self) && !HasUncommittedConfiguration)
        {
            BecomeFollower(CurrentTerm, leader: null, now);
        }
    }

    /// <summary>
    /// Answers a message from a node that a committed removal tombstoned with <see cref="Removed"/>,
    /// so that it wipes itself instead of disrupting elections. Only committed removals count: a
    /// removal that a new leader may still truncate never makes a node wipe itself.
    /// </summary>
    /// <returns>Whether the sender is tombstoned, and the message must be ignored.</returns>
    private bool AnswerTombstoned(NodeId from)
    {
        if (!CommittedConfiguration.IsTombstoned(from))
        {
            return false;
        }

        Send(from, new Removed());
        return true;
    }

    /// <summary>
    /// After the commit index moved: a node whose own removal committed is removed, and a leader
    /// tells each node whose removal just committed.
    /// </summary>
    private void OnCommitAdvanced(long commitBefore, DateTimeOffset now)
    {
        if (CommitIndex == commitBefore)
        {
            return;
        }

        var committed = CommittedConfiguration;
        if (committed.IsTombstoned(Self))
        {
            BecomeRemoved(now);
            return;
        }

        if (Role == RaftRole.Leader)
        {
            foreach (var node in committed.Tombstones.Except(ConfigurationAt(commitBefore).Tombstones))
            {
                Send(node, new Removed());
            }
        }
    }

    /// <summary>
    /// Stops this node for good: it no longer votes, campaigns, leads or answers. What it was about
    /// to send in this step is dropped.
    /// </summary>
    private void BecomeRemoved(DateTimeOffset now)
    {
        BecomeFollower(CurrentTerm, leader: null, now);
        IsRemoved = true;
    }

    /// <summary>
    /// Gets the highest value that a majority of the voters hold, given each voter's value. This
    /// node counts only if it is a voter.
    /// </summary>
    private long MajorityValue(Func<NodeId, long> valueOf)
    {
        var values = new List<long>(Configuration.Voters.Count);
        foreach (var voter in Configuration.Voters)
        {
            values.Add(valueOf(voter));
        }

        if (values.Count == 0)
        {
            return 0;
        }

        values.Sort();
        return values[^Quorum];
    }
}
