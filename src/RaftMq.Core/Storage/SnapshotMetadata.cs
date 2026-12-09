namespace RaftMq.Storage;

/// <summary>
/// What a stored snapshot covers: the log prefix it replaces and the cluster configuration as of its
/// last entry. Instances are immutable.
/// </summary>
public sealed record SnapshotMetadata
{
    /// <summary>
    /// Creates snapshot metadata.
    /// </summary>
    /// <param name="lastIncludedIndex">The index of the last entry the snapshot replaces, starting at 1.</param>
    /// <param name="lastIncludedTerm">The term of the entry at <paramref name="lastIncludedIndex"/>, starting at 1.</param>
    /// <param name="configuration">The cluster configuration as of <paramref name="lastIncludedIndex"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="lastIncludedIndex"/> or <paramref name="lastIncludedTerm"/> is less than 1.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public SnapshotMetadata(long lastIncludedIndex, long lastIncludedTerm, ClusterConfiguration configuration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lastIncludedIndex, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(lastIncludedTerm, 1);
        ArgumentNullException.ThrowIfNull(configuration);

        LastIncludedIndex = lastIncludedIndex;
        LastIncludedTerm = lastIncludedTerm;
        Configuration = configuration;
    }

    /// <summary>
    /// Gets the index of the last entry the snapshot replaces.
    /// </summary>
    public long LastIncludedIndex { get; }

    /// <summary>
    /// Gets the term of the entry at <see cref="LastIncludedIndex"/>.
    /// </summary>
    public long LastIncludedTerm { get; }

    /// <summary>
    /// Gets the cluster configuration as of <see cref="LastIncludedIndex"/>.
    /// </summary>
    public ClusterConfiguration Configuration { get; }
}
