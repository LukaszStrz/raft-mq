namespace RaftMq;

/// <summary>
/// The role a node plays in the Raft cluster.
/// </summary>
public enum RaftRole
{
    /// <summary>A voter that follows the current leader.</summary>
    Follower = 0,

    /// <summary>A voter that runs a PreVote round before it starts a real election.</summary>
    PreCandidate = 1,

    /// <summary>A voter that has started an election in a new term.</summary>
    Candidate = 2,

    /// <summary>The node that accepts proposals and replicates the log.</summary>
    Leader = 3,

    /// <summary>A non-voting member that receives the log but does not vote or count toward quorum.</summary>
    Learner = 4,
}
