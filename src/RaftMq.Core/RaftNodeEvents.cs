namespace RaftMq;

/// <summary>
/// Describes a change of the leader a node knows, raised by <see cref="IRaftNode.LeaderChanged"/>.
/// </summary>
public sealed class LeaderChangedEventArgs : EventArgs
{
    /// <summary>
    /// Creates the event data.
    /// </summary>
    /// <param name="previousLeader">The leader the node knew before, or <see langword="null"/>.</param>
    /// <param name="leader">The leader the node knows now, or <see langword="null"/> if it knows none.</param>
    /// <param name="term">The node's term when the change happened.</param>
    public LeaderChangedEventArgs(NodeId? previousLeader, NodeId? leader, long term)
    {
        PreviousLeader = previousLeader;
        Leader = leader;
        Term = term;
    }

    /// <summary>
    /// Gets the leader the node knew before, or <see langword="null"/> if it knew none.
    /// </summary>
    public NodeId? PreviousLeader { get; }

    /// <summary>
    /// Gets the leader the node knows now, or <see langword="null"/> if it knows none.
    /// </summary>
    public NodeId? Leader { get; }

    /// <summary>
    /// Gets the node's term when the change happened.
    /// </summary>
    public long Term { get; }
}

/// <summary>
/// Describes a change of a node's role, raised by <see cref="IRaftNode.RoleChanged"/>.
/// </summary>
public sealed class RoleChangedEventArgs : EventArgs
{
    /// <summary>
    /// Creates the event data.
    /// </summary>
    /// <param name="previousRole">The node's role before the change.</param>
    /// <param name="role">The node's role after the change.</param>
    /// <param name="term">The node's term when the change happened.</param>
    public RoleChangedEventArgs(RaftRole previousRole, RaftRole role, long term)
    {
        PreviousRole = previousRole;
        Role = role;
        Term = term;
    }

    /// <summary>
    /// Gets the node's role before the change.
    /// </summary>
    public RaftRole PreviousRole { get; }

    /// <summary>
    /// Gets the node's role after the change.
    /// </summary>
    public RaftRole Role { get; }

    /// <summary>
    /// Gets the node's term when the change happened.
    /// </summary>
    public long Term { get; }
}

/// <summary>
/// Describes a change of the configuration in effect on a node, raised by
/// <see cref="IRaftNode.MembershipChanged"/>.
/// </summary>
public sealed class MembershipChangedEventArgs : EventArgs
{
    /// <summary>
    /// Creates the event data.
    /// </summary>
    /// <param name="previousConfiguration">The configuration in effect before the change.</param>
    /// <param name="configuration">The configuration in effect after the change.</param>
    /// <param name="term">The node's term when the change happened.</param>
    /// <exception cref="ArgumentNullException">A configuration is null.</exception>
    public MembershipChangedEventArgs(ClusterConfiguration previousConfiguration, ClusterConfiguration configuration, long term)
    {
        ArgumentNullException.ThrowIfNull(previousConfiguration);
        ArgumentNullException.ThrowIfNull(configuration);
        PreviousConfiguration = previousConfiguration;
        Configuration = configuration;
        Term = term;
    }

    /// <summary>
    /// Gets the configuration in effect before the change.
    /// </summary>
    public ClusterConfiguration PreviousConfiguration { get; }

    /// <summary>
    /// Gets the configuration in effect after the change.
    /// </summary>
    public ClusterConfiguration Configuration { get; }

    /// <summary>
    /// Gets the node's term when the change happened.
    /// </summary>
    public long Term { get; }
}
