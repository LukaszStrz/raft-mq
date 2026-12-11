using System.Collections.Immutable;
using Microsoft.Extensions.Options;
using RaftMq.Discovery;
using RaftMq.Engine;
using RaftMq.Messages;

namespace RaftMq.Hosting;

/// <summary>
/// Checks <see cref="RaftMqOptions"/> when the host starts, and reports every problem at once.
/// The limits that depend on the transport (<see cref="RaftMqOptions.MaxBatchBytes"/> and
/// <see cref="RaftMqOptions.SnapshotChunkBytes"/> against its largest message) are checked when the
/// node starts, by <see cref="RaftNodeBuilder.StartAsync"/>.
/// </summary>
internal sealed class RaftMqOptionsValidator : IValidateOptions<RaftMqOptions>
{
    /// <summary>
    /// How many times longer than the longest election timeout and the discovery heartbeat interval
    /// the stale node timeout must be.
    /// </summary>
    internal const int StaleNodeTimeoutFactor = 2;

    public ValidateOptionsResult Validate(string? name, RaftMqOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (string.IsNullOrEmpty(options.ClusterName))
        {
            failures.Add("RaftMqOptions.ClusterName is required.");
        }

        if (options.NodeId is { } id && id == default)
        {
            failures.Add("RaftMqOptions.NodeId must not be the all-zero id; leave it null to use a new id on every start.");
        }

        if (options.Bootstrap is null)
        {
            failures.Add("RaftMqOptions.Bootstrap is required.");
        }

        ValidateMetadata(options, failures);
        ValidateTiming(options, failures);
        ValidateReplication(options, failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateMetadata(RaftMqOptions options, List<string> failures)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in options.Metadata)
        {
            if (string.IsNullOrEmpty(key) || value is null)
            {
                failures.Add("RaftMqOptions.Metadata keys must not be empty, and values must not be null.");
                return;
            }

            builder[key] = value;
        }

        if (!DiscoveryTable.WithinLimits(new Announce(string.Empty, default, builder.ToImmutable(), [])))
        {
            failures.Add($"RaftMqOptions.Metadata may hold at most {DiscoveryTable.MaxMetadataEntries} key/values and {DiscoveryTable.MaxMetadataLength} characters.");
        }
    }

    private static void ValidateTiming(RaftMqOptions options, List<string> failures)
    {
        Positive(options.HeartbeatInterval, nameof(RaftMqOptions.HeartbeatInterval), failures);
        Positive(options.ElectionTimeoutMin, nameof(RaftMqOptions.ElectionTimeoutMin), failures);
        Positive(options.DiscoveryHeartbeatInterval, nameof(RaftMqOptions.DiscoveryHeartbeatInterval), failures);
        Positive(options.BootstrapTimeout, nameof(RaftMqOptions.BootstrapTimeout), failures);
        Positive(options.LeaveTimeout, nameof(RaftMqOptions.LeaveTimeout), failures);
        Positive(options.ClientSessionTimeout, nameof(RaftMqOptions.ClientSessionTimeout), failures);
        Positive(options.ProposalRetryWindow, nameof(RaftMqOptions.ProposalRetryWindow), failures);

        if (options.ElectionTimeoutMax < options.ElectionTimeoutMin)
        {
            failures.Add($"RaftMqOptions.ElectionTimeoutMax ({options.ElectionTimeoutMax}) must not be shorter than ElectionTimeoutMin ({options.ElectionTimeoutMin}).");
        }

        if (options.HeartbeatInterval >= options.ElectionTimeoutMin)
        {
            failures.Add($"RaftMqOptions.HeartbeatInterval ({options.HeartbeatInterval}) must be shorter than ElectionTimeoutMin ({options.ElectionTimeoutMin}), or followers start elections while the leader is healthy.");
        }

        var staleFloor = StaleNodeTimeoutFactor * (options.ElectionTimeoutMax > options.DiscoveryHeartbeatInterval
            ? options.ElectionTimeoutMax
            : options.DiscoveryHeartbeatInterval);
        if (options.StaleNodeTimeout < staleFloor)
        {
            failures.Add($"RaftMqOptions.StaleNodeTimeout ({options.StaleNodeTimeout}) must be at least {StaleNodeTimeoutFactor} times both ElectionTimeoutMax and DiscoveryHeartbeatInterval ({staleFloor}), or healthy members look stale after a leader change or a lost heartbeat.");
        }

        if (options.ProposalRetryWindow >= options.ClientSessionTimeout)
        {
            failures.Add($"RaftMqOptions.ProposalRetryWindow ({options.ProposalRetryWindow}) must be shorter than ClientSessionTimeout ({options.ClientSessionTimeout}), or a retry may find its session expired and apply the command twice.");
        }
    }

    private static void ValidateReplication(RaftMqOptions options, List<string> failures)
    {
        if (options.MaxBatchBytes < LogEntrySize.Overhead)
        {
            failures.Add($"RaftMqOptions.MaxBatchBytes ({options.MaxBatchBytes}) must be at least {LogEntrySize.Overhead}.");
        }

        if (options.MinVoters < 1)
        {
            failures.Add($"RaftMqOptions.MinVoters ({options.MinVoters}) must be at least 1.");
        }

        if (options.SnapshotChunkBytes < 1)
        {
            failures.Add($"RaftMqOptions.SnapshotChunkBytes ({options.SnapshotChunkBytes}) must be positive.");
        }

        if (options.SnapshotThresholdEntries < 1)
        {
            failures.Add($"RaftMqOptions.SnapshotThresholdEntries ({options.SnapshotThresholdEntries}) must be positive.");
        }

        if (options.SnapshotThresholdBytes < 1)
        {
            failures.Add($"RaftMqOptions.SnapshotThresholdBytes ({options.SnapshotThresholdBytes}) must be positive.");
        }
    }

    private static void Positive(TimeSpan value, string name, List<string> failures)
    {
        if (value <= TimeSpan.Zero)
        {
            failures.Add($"RaftMqOptions.{name} ({value}) must be positive.");
        }
    }
}
