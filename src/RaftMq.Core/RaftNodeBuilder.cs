using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Discovery;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Storage;
using RaftMq.Transport;

namespace RaftMq;

/// <summary>
/// Configures and starts a Raft node without dependency injection, for console tools and tests.
/// </summary>
/// <remarks>
/// <para>
/// The started node owns the transport and storage it was given: it disposes them when it is
/// disposed, or when it fails to start. A builder starts at most one node.
/// </para>
/// <para>
/// Storage that is not durable, such as <see cref="InMemoryStorage"/>, forgets the node's term,
/// vote and log when the process stops. Restarting such a node under the same
/// <see cref="NodeId"/> can break Raft safety: it may vote twice in one term or lose entries it
/// acknowledged. Leave <see cref="WithNodeId"/> unset with such storage, so the node gets a new id
/// on every start, unless the storage outlives the node (as in tests).
/// </para>
/// <para>
/// A node that was removed from the cluster, or that locked a bootstrap set which did not form a
/// cluster in time, wipes its storage and stops. Its id must never be used again: start the next
/// node with a new one.
/// </para>
/// </remarks>
public sealed class RaftNodeBuilder
{
    private readonly string _clusterName;
    private NodeId? _nodeId;
    private BootstrapMode? _bootstrap;
    private ITransport? _transport;
    private IRaftStorage? _storage;
    private IStateMachine? _stateMachine;
    private TimeProvider _timeProvider = TimeProvider.System;
    private ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;
    private IMeterFactory? _meterFactory;
    private ClusterConfiguration? _staticConfiguration;
    private RaftTimingOptions _timing = RaftTimingOptions.Default;
    private RaftReplicationOptions _replication = RaftReplicationOptions.Default;
    private Random? _random;
    private ImmutableDictionary<string, string> _metadata = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);
    private bool _forwardProposals = true;
    private bool _autoMembership = true;
    private bool _started;

    /// <summary>
    /// Creates a builder for a node of the cluster <paramref name="clusterName"/>.
    /// </summary>
    /// <param name="clusterName">The cluster's name. Nodes with the same name on the same broker form one cluster.</param>
    /// <exception cref="ArgumentNullException"><paramref name="clusterName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="clusterName"/> is empty.</exception>
    public RaftNodeBuilder(string clusterName)
    {
        ArgumentException.ThrowIfNullOrEmpty(clusterName);
        _clusterName = clusterName;
    }

    /// <summary>
    /// Sets the node's id. Without it, the node uses a new id, which is right only for a node
    /// whose storage holds nothing yet.
    /// </summary>
    /// <param name="nodeId">The node's id.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="nodeId"/> is the all-zero id.</exception>
    public RaftNodeBuilder WithNodeId(NodeId nodeId)
    {
        if (nodeId == default)
        {
            throw new ArgumentException("The node id must be valid.", nameof(nodeId));
        }

        _nodeId = nodeId;
        return this;
    }

    /// <summary>
    /// Sets how the node forms the cluster's first configuration when its storage holds none. The
    /// default is <see cref="BootstrapMode.ExpectInitialMembers(int)"/> with 3 members.
    /// </summary>
    /// <param name="mode">The bootstrap mode.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mode"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder WithBootstrap(BootstrapMode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        _bootstrap = mode;
        return this;
    }

    /// <summary>
    /// Sets the transport the node talks to the cluster through. It is required.
    /// </summary>
    /// <param name="transport">A transport that has not been started.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transport"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder UseTransport(ITransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        return this;
    }

    /// <summary>
    /// Sets the storage for the node's term, vote and log. The default is a new <see cref="InMemoryStorage"/>.
    /// </summary>
    /// <param name="storage">The storage.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="storage"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder UseStorage(IRaftStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _storage = storage;
        return this;
    }

    /// <summary>
    /// Sets the state machine the node applies committed commands to. It is required.
    /// </summary>
    /// <param name="stateMachine">The state machine. The node does not dispose it.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stateMachine"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder UseStateMachine(IStateMachine stateMachine)
    {
        ArgumentNullException.ThrowIfNull(stateMachine);
        _stateMachine = stateMachine;
        return this;
    }

    /// <summary>
    /// Sets the clock for the node's timers. The default is <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <param name="timeProvider">The clock.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder UseTimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        return this;
    }

    /// <summary>
    /// Sets where the node logs. The default logs nothing.
    /// </summary>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="loggerFactory"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _loggerFactory = loggerFactory;
        return this;
    }

    /// <summary>
    /// Sets the factory that creates the meter the node reports its metrics to (see
    /// <see cref="RaftMqDiagnostics"/>). Without one, the node reports to a meter shared by the
    /// whole process. The hosted service passes the application's <see cref="IMeterFactory"/>.
    /// </summary>
    /// <param name="meterFactory">The meter factory.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="meterFactory"/> is <see langword="null"/>.</exception>
    public RaftNodeBuilder UseMeterFactory(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meterFactory = meterFactory;
        return this;
    }

    /// <summary>
    /// Adds a key/value to the metadata the node announces on the control channel, such as its host
    /// or zone. Other nodes and observers see it in <see cref="DiscoveredNode.Metadata"/>.
    /// Setting a key again replaces its value.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="key"/> is empty, or the metadata would exceed 64 key/values or 8,192 characters
    /// in total, the most other nodes accept.
    /// </exception>
    public RaftNodeBuilder WithMetadata(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        var metadata = _metadata.SetItem(key, value);
        if (!DiscoveryTable.WithinLimits(new Announce(string.Empty, default, metadata, [])))
        {
            throw new ArgumentException(
                $"The metadata may hold at most {DiscoveryTable.MaxMetadataEntries} key/values and {DiscoveryTable.MaxMetadataLength} characters.",
                nameof(value));
        }

        _metadata = metadata;
        return this;
    }

    /// <summary>
    /// Sets whether a node that is not the leader forwards proposals to the leader it knows. It is
    /// on by default; with it off, <see cref="IRaftNode.ProposeAsync(ReadOnlyMemory{byte}, CancellationToken)"/> on such a node throws
    /// <see cref="NotLeaderException"/> naming the leader.
    /// </summary>
    /// <param name="enabled">Whether to forward proposals.</param>
    /// <returns>This builder.</returns>
    public RaftNodeBuilder WithProposalForwarding(bool enabled)
    {
        _forwardProposals = enabled;
        return this;
    }

    /// <summary>
    /// Sets whether membership is automatic. It is on by default: the leader adds every node it
    /// hears on the control channel (one that is not a member and was never removed) as a learner,
    /// and promotes it to voter once it has caught up. With it off (manual mode) discovery still
    /// reports nodes in <see cref="IRaftNode.DiscoveredNodes"/>, and the application changes the
    /// membership with <see cref="IRaftNode.AddMemberAsync"/> and <see cref="IRaftNode.RemoveMemberAsync"/>.
    /// </summary>
    /// <param name="enabled">Whether the leader adds and promotes nodes on its own.</param>
    /// <returns>This builder.</returns>
    public RaftNodeBuilder WithAutoMembership(bool enabled)
    {
        _autoMembership = enabled;
        return this;
    }

    /// <summary>
    /// Starts the node: loads its storage, joins the transport and starts its event loop.
    /// </summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The running node.</returns>
    /// <exception cref="InvalidOperationException">
    /// No transport or state machine is set, this builder already started a node, the storage
    /// holds a node's state but no node id is set, or a full log batch or snapshot chunk would not
    /// fit the transport's largest message (<see cref="ITransport.MaxMessageSize"/>).
    /// </exception>
    public async Task<IRaftNode> StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            throw new InvalidOperationException("This builder already started a node. Use a new builder, transport and storage for another one.");
        }

        if (_transport is null)
        {
            throw new InvalidOperationException("No transport is set. Call UseTransport first.");
        }

        if (_stateMachine is null)
        {
            throw new InvalidOperationException("No state machine is set. Call UseStateMachine first.");
        }

        _started = true;
        var limitError = CheckMessageLimits(_transport.MaxMessageSize, _clusterName, _replication);
        if (limitError is not null)
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
            if (_storage is not null)
            {
                await _storage.DisposeAsync().ConfigureAwait(false);
            }

            throw new InvalidOperationException(limitError);
        }

        var bootstrap = _bootstrap ?? BootstrapMode.ExpectInitialMembers(3);
        var settings = new RaftNodeSettings(
            _clusterName,
            _nodeId,
            bootstrap,
            _staticConfiguration,
            _transport,
            _storage ?? new InMemoryStorage(),
            _timeProvider,
            _loggerFactory,
            _timing,
            _replication with
            {
                AutoMembership = _autoMembership,
                MinVoters = Math.Min(_replication.MinVoters, InitialSize(bootstrap)),
            },
            _random ?? new Random(),
            JsonMessageSerializer.Default,
            _stateMachine,
            _metadata,
            _forwardProposals,
            _meterFactory);
        return await RaftNode.StartAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Room left in every message for the envelope around a log batch or snapshot chunk (ids,
    /// incarnation, terms, indexes and field names), on top of the cluster name.
    /// </summary>
    internal const int EnvelopeAllowance = 4096;

    /// <summary>
    /// Checks that the largest <c>AppendEntries</c> batch and the largest snapshot chunk, once
    /// encoded and wrapped in an envelope, fit a message of <paramref name="maxMessageSize"/> bytes.
    /// </summary>
    /// <returns>A message describing the problem, or <see langword="null"/> if both fit.</returns>
    internal static string? CheckMessageLimits(int maxMessageSize, string clusterName, RaftReplicationOptions replication)
    {
        // JSON may escape every character of the cluster name as six characters.
        long room = (long)maxMessageSize - EnvelopeAllowance - (6L * clusterName.Length);
        if (replication.MaxBatchBytes > room)
        {
            return $"MaxBatchBytes ({replication.MaxBatchBytes}) with the message envelope does not fit the transport's largest message ({maxMessageSize} bytes). Lower MaxBatchBytes to at most {Math.Max(room, 0)}, or raise the transport's message size limit.";
        }

        long encodedChunk = 4L * ((replication.SnapshotChunkBytes + 2L) / 3);
        if (encodedChunk > room)
        {
            return $"SnapshotChunkBytes ({replication.SnapshotChunkBytes}) does not fit the transport's largest message ({maxMessageSize} bytes) once base64-encoded with the message envelope. Lower SnapshotChunkBytes to at most {Math.Max(room / 4 * 3, 0)}, or raise the transport's message size limit.";
        }

        return null;
    }

    /// <summary>
    /// Gets how many voters the cluster starts with: the spec's <c>MinVoters</c> floor is capped to
    /// it, so a cluster started smaller than the floor may shrink back to its initial size.
    /// </summary>
    private int InitialSize(BootstrapMode bootstrap) => _staticConfiguration is { } configuration
        ? Math.Max(configuration.Voters.Count, 1)
        : bootstrap is BootstrapMode.ExpectInitialMembersMode expect ? expect.Count : 1;

    /// <summary>
    /// Test hook: forms the cluster from a fixed configuration instead of a bootstrap mode, to run
    /// static clusters. Only tests use it.
    /// </summary>
    internal RaftNodeBuilder WithStaticConfiguration(ClusterConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _staticConfiguration = configuration;
        return this;
    }

    /// <summary>
    /// Test hook: sets the engine's timers.
    /// </summary>
    internal RaftNodeBuilder WithTiming(RaftTimingOptions timing)
    {
        ArgumentNullException.ThrowIfNull(timing);
        timing.Validate();
        _timing = timing;
        return this;
    }

    /// <summary>
    /// Test hook: sets the batching and pipelining limits.
    /// </summary>
    internal RaftNodeBuilder WithReplication(RaftReplicationOptions replication)
    {
        ArgumentNullException.ThrowIfNull(replication);
        replication.Validate();
        _replication = replication;
        return this;
    }

    /// <summary>
    /// Test hook: sets the source of election timeout jitter, for reproducible runs.
    /// </summary>
    internal RaftNodeBuilder WithRandom(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        _random = random;
        return this;
    }
}
