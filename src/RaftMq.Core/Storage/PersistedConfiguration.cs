namespace RaftMq.Storage;

/// <summary>
/// The cluster configuration a node runs with, and the incarnation of the cluster it belongs to.
/// Instances are immutable.
/// </summary>
public sealed record PersistedConfiguration
{
    /// <summary>
    /// Creates a persisted configuration.
    /// </summary>
    /// <param name="incarnation">The id of the cluster instance: a hash of its bootstrap configuration.</param>
    /// <param name="configuration">The cluster configuration.</param>
    /// <exception cref="ArgumentException"><paramref name="incarnation"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="incarnation"/> or <paramref name="configuration"/> is <see langword="null"/>.
    /// </exception>
    public PersistedConfiguration(string incarnation, ClusterConfiguration configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(incarnation);
        ArgumentNullException.ThrowIfNull(configuration);

        Incarnation = incarnation;
        Configuration = configuration;
    }

    /// <summary>
    /// Gets the id of the cluster instance the node belongs to: a hash of its bootstrap configuration.
    /// </summary>
    public string Incarnation { get; }

    /// <summary>
    /// Gets the cluster configuration.
    /// </summary>
    public ClusterConfiguration Configuration { get; }
}
