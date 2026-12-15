using RaftMq.Engine;

namespace RaftMq.Hosting;

/// <summary>
/// Options for a node hosted with dependency injection
/// (<see cref="Microsoft.Extensions.DependencyInjection.RaftMqServiceCollectionExtensions.AddRaftMq"/>).
/// They are validated when the host starts: invalid options stop the start with an
/// <see cref="Microsoft.Extensions.Options.OptionsValidationException"/> that lists every problem.
/// </summary>
/// <remarks>
/// The timing defaults are chosen for a broker hop of about 1–10 ms. Every node of a cluster should
/// use the same timing.
/// </remarks>
public sealed class RaftMqOptions
{
    /// <summary>
    /// Gets or sets the cluster's name. Nodes with the same name on the same broker form one
    /// cluster. It is required.
    /// </summary>
    public string ClusterName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the node's id. Leave it <see langword="null"/> to use a new id on every start,
    /// which is right for storage that does not persist, such as <see cref="Storage.InMemoryStorage"/>.
    /// With <c>UseFileStorage</c> the host stores the id in the storage directory, so this is
    /// optional there and only names the node on its first start. Set it, for example with
    /// <see cref="NodeId.FromEnvironmentOrNew()"/>, for other storage that outlives the process, so
    /// that the node recognizes its own state on the next start.
    /// </summary>
    /// <remarks>
    /// When the node gives up its identity (it is removed from the cluster, its bootstrap timed
    /// out, or its cluster dissolved), the host starts a new node with a new id, whatever this
    /// property holds. Only <c>UseFileStorage</c> remembers that new id across a restart; with other
    /// storage that outlives the process, the application must keep it.
    /// </remarks>
    public NodeId? NodeId { get; set; }

    /// <summary>
    /// Gets or sets how the node forms the cluster's first configuration when its storage holds
    /// none. The default is <see cref="BootstrapMode.ExpectInitialMembers(int)"/> with 3 members.
    /// </summary>
    public BootstrapMode Bootstrap { get; set; } = BootstrapMode.ExpectInitialMembers(3);

    /// <summary>
    /// Gets or sets whether membership is automatic: the leader adds every node it hears as a
    /// learner, promotes it once it caught up, and removes stale members. The default is
    /// <see langword="true"/>; see <see cref="RaftNodeBuilder.WithAutoMembership"/>.
    /// </summary>
    public bool AutoMembership { get; set; } = true;

    /// <summary>
    /// Gets or sets whether a node that is not the leader forwards proposals to the leader. The
    /// default is <see langword="true"/>; see <see cref="RaftNodeBuilder.WithProposalForwarding"/>.
    /// </summary>
    public bool ProposalForwarding { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the node leaves the cluster gracefully
    /// (<see cref="IRaftNode.LeaveAsync"/>) when the host stops. With it off the node just stops, as
    /// if the process had crashed, and stays a member: it resumes on the next start with the same
    /// id and storage.
    /// </summary>
    /// <remarks>
    /// The default, <see langword="null"/>, chooses by the storage: a node whose storage outlives
    /// the process (<see cref="Storage.IRaftStorage.IsDurable"/>, such as
    /// <see cref="Storage.FileStorage"/>) stays a member, so that it resumes after a restart; a node
    /// whose storage does not (<see cref="Storage.InMemoryStorage"/>) leaves, since it comes back
    /// as a new node anyway. A node that is the cluster's only voter never leaves, whatever this
    /// says: there is no one to hand the cluster to.
    /// </remarks>
    public bool? LeaveOnShutdown { get; set; }

    /// <summary>
    /// Gets the key/values the node announces on the control channel, such as its host or zone.
    /// At most 64 key/values and 8,192 characters in total; see <see cref="RaftNodeBuilder.WithMetadata"/>.
    /// </summary>
    public IDictionary<string, string> Metadata { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets how often the leader sends heartbeats to its followers. The default is 150 ms;
    /// it must be shorter than <see cref="ElectionTimeoutMin"/>.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = RaftTimingOptions.Default.HeartbeatInterval;

    /// <summary>
    /// Gets or sets the shortest election timeout. Each election timeout is drawn at random between
    /// this and <see cref="ElectionTimeoutMax"/>. The default is 1 s.
    /// </summary>
    public TimeSpan ElectionTimeoutMin { get; set; } = RaftTimingOptions.Default.ElectionTimeoutMin;

    /// <summary>
    /// Gets or sets the longest election timeout. The default is 2 s.
    /// </summary>
    public TimeSpan ElectionTimeoutMax { get; set; } = RaftTimingOptions.Default.ElectionTimeoutMax;

    /// <summary>
    /// Gets or sets how often the node sends a discovery heartbeat on the control channel. The
    /// default is 1 s.
    /// </summary>
    public TimeSpan DiscoveryHeartbeatInterval { get; set; } = RaftTimingOptions.Default.DiscoveryHeartbeatInterval;

    /// <summary>
    /// Gets or sets how long a node that locked a bootstrap set waits for it to commit before it
    /// gives up its identity, and how long at most a starting node waits for the leader of an
    /// existing cluster whose members it hears before it bootstraps on its own. The default is 30 s.
    /// </summary>
    public TimeSpan BootstrapTimeout { get; set; } = RaftTimingOptions.Default.BootstrapTimeout;

    /// <summary>
    /// Gets or sets how long a member may stay silent before the leader demotes or removes it. The
    /// default is 30 s; it must be at least twice <see cref="ElectionTimeoutMax"/> and twice
    /// <see cref="DiscoveryHeartbeatInterval"/>, so that a leader change or a lost heartbeat never
    /// makes a healthy member look stale.
    /// </summary>
    public TimeSpan StaleNodeTimeout { get; set; } = RaftTimingOptions.Default.StaleNodeTimeout;

    /// <summary>
    /// Gets or sets the fewest voters the leader keeps when it demotes or removes stale members.
    /// The default is 3; a cluster that started with fewer voters keeps at least as many as it
    /// started with. A stale voter the floor keeps stays a voter, and the leader reports itself
    /// degraded (<see cref="RaftNodeStatus.IsDegraded"/>).
    /// </summary>
    public int MinVoters { get; set; } = RaftReplicationOptions.Default.MinVoters;

    /// <summary>
    /// Gets or sets how long <see cref="IRaftNode.LeaveAsync"/> waits for the cluster to remove the
    /// node. The default is 10 s.
    /// </summary>
    public TimeSpan LeaveTimeout { get; set; } = RaftTimingOptions.Default.LeaveTimeout;

    /// <summary>
    /// Gets or sets how long a client session may stay idle, in cluster time, before every node
    /// expires it. The default is 1 hour; it must be longer than <see cref="ProposalRetryWindow"/>.
    /// </summary>
    public TimeSpan ClientSessionTimeout { get; set; } = RaftTimingOptions.Default.ClientSessionTimeout;

    /// <summary>
    /// Gets or sets how long after an unknown outcome a retry with the same proposal id is safe. The
    /// default is 1 minute; it must be shorter than <see cref="ClientSessionTimeout"/>.
    /// </summary>
    public TimeSpan ProposalRetryWindow { get; set; } = RaftTimingOptions.Default.ProposalRetryWindow;

    /// <summary>
    /// Gets or sets the most log entry bytes the leader sends in one <c>AppendEntries</c>, and so
    /// the largest command it accepts. The default is 256 KiB; with the message envelope it must
    /// fit the transport's largest message, which is checked when the node starts.
    /// </summary>
    public int MaxBatchBytes { get; set; } = RaftReplicationOptions.Default.MaxBatchBytes;

    /// <summary>
    /// Gets or sets the size of the snapshot chunks the leader sends to a follower that is too far
    /// behind. The default is 256 KiB; encoded, with the message envelope, it must fit the
    /// transport's largest message, which is checked when the node starts.
    /// </summary>
    public int SnapshotChunkBytes { get; set; } = RaftReplicationOptions.Default.SnapshotChunkBytes;

    /// <summary>
    /// Gets or sets after how many applied entries the node takes a snapshot and compacts its log.
    /// The default is 10,000.
    /// </summary>
    public int SnapshotThresholdEntries { get; set; } = RaftReplicationOptions.Default.SnapshotThresholdEntries;

    /// <summary>
    /// Gets or sets after how many applied payload bytes the node takes a snapshot and compacts its
    /// log. The default is 64 MiB.
    /// </summary>
    public long SnapshotThresholdBytes { get; set; } = RaftReplicationOptions.Default.SnapshotThresholdBytes;

    /// <summary>
    /// Gets the engine timing these options describe.
    /// </summary>
    internal RaftTimingOptions ToTiming() => RaftTimingOptions.Default with
    {
        HeartbeatInterval = HeartbeatInterval,
        ElectionTimeoutMin = ElectionTimeoutMin,
        ElectionTimeoutMax = ElectionTimeoutMax,
        DiscoveryHeartbeatInterval = DiscoveryHeartbeatInterval,
        BootstrapTimeout = BootstrapTimeout,
        StaleNodeTimeout = StaleNodeTimeout,
        LeaveTimeout = LeaveTimeout,
        ClientSessionTimeout = ClientSessionTimeout,
        ProposalRetryWindow = ProposalRetryWindow,
    };

    /// <summary>
    /// Gets the engine replication limits these options describe.
    /// </summary>
    internal RaftReplicationOptions ToReplication() => RaftReplicationOptions.Default with
    {
        MaxBatchBytes = MaxBatchBytes,
        SnapshotChunkBytes = SnapshotChunkBytes,
        SnapshotThresholdEntries = SnapshotThresholdEntries,
        SnapshotThresholdBytes = SnapshotThresholdBytes,
        AutoMembership = AutoMembership,
        MinVoters = MinVoters,
    };
}
