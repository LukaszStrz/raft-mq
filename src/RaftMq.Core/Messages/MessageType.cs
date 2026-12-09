namespace RaftMq.Messages;

/// <summary>
/// The type of a message on the wire: the envelope's <c>type</c> field. This is the complete V1
/// list.
/// </summary>
public enum MessageType
{
    /// <summary>A (pre)candidate asks for a vote. Body: <see cref="Messages.RequestVote"/>.</summary>
    RequestVote = 0,

    /// <summary>The answer to a <see cref="RequestVote"/>. Body: <see cref="Messages.RequestVoteResult"/>.</summary>
    RequestVoteResult = 1,

    /// <summary>The leader replicates log entries, or sends a heartbeat. Body: <see cref="Messages.AppendEntries"/>.</summary>
    AppendEntries = 2,

    /// <summary>The answer to an <see cref="AppendEntries"/>. Body: <see cref="Messages.AppendEntriesResult"/>.</summary>
    AppendEntriesResult = 3,

    /// <summary>The leader sends one chunk of a snapshot. Body: <see cref="Messages.InstallSnapshot"/>.</summary>
    InstallSnapshot = 4,

    /// <summary>The answer to an <see cref="InstallSnapshot"/>. Body: <see cref="Messages.InstallSnapshotResult"/>.</summary>
    InstallSnapshotResult = 5,

    /// <summary>The leader tells a follower to start an election now, to transfer leadership. Body: <see cref="Messages.TimeoutNow"/>.</summary>
    TimeoutNow = 6,

    /// <summary>A follower asks the leader for a read index. Body: <see cref="Messages.ReadIndex"/>.</summary>
    ReadIndex = 7,

    /// <summary>The answer to a <see cref="ReadIndex"/>. Body: <see cref="Messages.ReadIndexResult"/>.</summary>
    ReadIndexResult = 8,

    /// <summary>A follower forwards a proposal to the leader. Body: <see cref="Messages.ForwardProposal"/>.</summary>
    ForwardProposal = 9,

    /// <summary>The answer to a <see cref="ForwardProposal"/>. Body: <see cref="Messages.ForwardProposalResult"/>.</summary>
    ForwardProposalResult = 10,

    /// <summary>A node announces itself on start. Body: <see cref="Messages.Announce"/>.</summary>
    Announce = 11,

    /// <summary>A node's periodic discovery heartbeat. Body: <see cref="Messages.Heartbeat"/>.</summary>
    Heartbeat = 12,

    /// <summary>A node leaves the cluster gracefully. Body: <see cref="Messages.Leave"/>.</summary>
    Leave = 13,

    /// <summary>A node locks its proposed bootstrap set. Body: <see cref="Messages.BootstrapLock"/>.</summary>
    BootstrapLock = 14,

    /// <summary>The leader tells a node that its removal has committed. Body: <see cref="Messages.Removed"/>.</summary>
    Removed = 15,
}
