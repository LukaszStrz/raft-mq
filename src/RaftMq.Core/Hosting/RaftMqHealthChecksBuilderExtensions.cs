using Microsoft.Extensions.Diagnostics.HealthChecks;
using RaftMq;
using RaftMq.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the raft-mq health check.
/// </summary>
public static class RaftMqHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds a health check for the node <see cref="RaftMqServiceCollectionExtensions.AddRaftMq"/>
    /// registers (or else for the <see cref="IRaftNode"/> registered in the service provider).
    /// </summary>
    /// <remarks>
    /// <para>The check reports:</para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="HealthStatus.Unhealthy"/> when the node has not started, stopped after a failure,
    /// left the cluster, or its cluster formed beside another cluster of the same name and cannot
    /// dissolve into it (<see cref="RaftNodeStatus.SplitBootstrapIncarnations"/>, <c>SplitBootstrap</c>).
    /// </description></item>
    /// <item><description>
    /// <see cref="HealthStatus.Degraded"/> when the node knows no leader, is still discovering,
    /// is being replaced by the host after giving up its identity, or leads a cluster that keeps a
    /// stale voter because of <c>MinVoters</c> (<see cref="RaftNodeStatus.IsDegraded"/>).
    /// </description></item>
    /// <item><description><see cref="HealthStatus.Healthy"/> otherwise.</description></item>
    /// </list>
    /// <para>
    /// A short leaderless spell during an election is normal and shows as Degraded, so a liveness
    /// probe should fail only on Unhealthy.
    /// </para>
    /// </remarks>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">The check's name.</param>
    /// <param name="failureStatus">The status to report if the check itself throws, or <see langword="null"/> for <see cref="HealthStatus.Unhealthy"/>.</param>
    /// <param name="tags">Tags to filter health checks by, or <see langword="null"/>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/> or empty.</exception>
    public static IHealthChecksBuilder AddRaftMqHealthCheck(
        this IHealthChecksBuilder builder,
        string name = "raftmq",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return builder.Add(new HealthCheckRegistration(
            name,
            static services => new RaftMqHealthCheck(services),
            failureStatus,
            tags));
    }
}
