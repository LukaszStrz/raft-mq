namespace RaftMq.Storage;

/// <summary>
/// When <see cref="FileStorage"/> forces log writes to the disk with <c>fsync</c>.
/// </summary>
public enum FlushMode
{
    /// <summary>
    /// Every write is on the disk when its task completes: term and vote, configuration, snapshots,
    /// and every log append and truncation. This is the default and the only mode that keeps Raft's
    /// safety promises after a power loss or an operating system crash.
    /// </summary>
    Always = 0,

    /// <summary>
    /// Term and vote, configuration, bootstrap lock and snapshots are still forced to the disk, but
    /// log appends and truncations are left to the operating system's cache. Writes are much faster
    /// and survive a crash of the process, but a power loss or an operating system crash can lose log
    /// entries the node already acknowledged, or bring back entries it removed, which can lose
    /// committed data. Use it only if you accept that risk.
    /// </summary>
    MetadataOnly = 1,
}
