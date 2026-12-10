namespace RaftMq.Engine;

/// <summary>
/// How the leader batches and pipelines log entries to each follower.
/// </summary>
internal sealed record RaftReplicationOptions
{
    /// <summary>
    /// Gets the default options.
    /// </summary>
    public static RaftReplicationOptions Default { get; } = new();

    /// <summary>
    /// Gets the largest total estimated size (<see cref="LogEntrySize.Estimate"/>) of the entries
    /// in one <c>AppendEntries</c>. The spec's default is 256 KiB. The leader refuses to append an
    /// entry larger than this, so every batch it builds fits.
    /// </summary>
    public int MaxBatchBytes { get; init; } = 256 * 1024;

    /// <summary>
    /// Gets how many <c>AppendEntries</c> carrying entries the leader may have unanswered per
    /// follower once that follower's log is known to match. A follower whose log position is still
    /// being probed gets one at a time.
    /// </summary>
    public int MaxInflightAppends { get; init; } = 8;

    /// <summary>
    /// Throws if a value cannot work.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBatchBytes, LogEntrySize.Overhead, nameof(MaxBatchBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInflightAppends, 1, nameof(MaxInflightAppends));
    }
}
