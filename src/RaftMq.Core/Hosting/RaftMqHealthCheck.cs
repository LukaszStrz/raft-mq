using Microsoft.Extensions.Diagnostics.HealthChecks;
using RaftMq.Engine;

namespace RaftMq.Hosting;

/// <summary>
/// The health check <see cref="Microsoft.Extensions.DependencyInjection.RaftMqHealthChecksBuilderExtensions.AddRaftMqHealthCheck"/>
/// registers: it reports the node <see cref="Microsoft.Extensions.DependencyInjection.RaftMqServiceCollectionExtensions.AddRaftMq"/>
/// hosts, or else the <see cref="IRaftNode"/> the application registered itself.
/// </summary>
internal sealed class RaftMqHealthCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (services.GetService(typeof(RaftNodeHost)) is RaftNodeHost host)
        {
            return Task.FromResult(Check(host));
        }

        if (services.GetService(typeof(IRaftNode)) is IRaftNode node)
        {
            return Task.FromResult(Check(node.GetStatus()));
        }

        return Task.FromResult(HealthCheckResult.Unhealthy("No Raft node is registered: call AddRaftMq, or register an IRaftNode."));
    }

    /// <summary>
    /// Reports the node a host runs, including the states between nodes that only the host knows.
    /// </summary>
    internal static HealthCheckResult Check(RaftNodeHost host)
    {
        if (host.CurrentNode is not { } node)
        {
            return HealthCheckResult.Unhealthy("The Raft node has not started.");
        }

        if (node.IsRemoved)
        {
            return host.HasLeft
                ? HealthCheckResult.Unhealthy($"Node {node.Id} left the cluster; the host starts no new node.")
                : HealthCheckResult.Degraded($"Node {node.Id} gave up its identity; the host is starting a new node, which joins the cluster.");
        }

        if (node.Completion.IsCompleted)
        {
            return HealthCheckResult.Unhealthy($"Node {node.Id} stopped after a failure; its calls fail until the application restarts.");
        }

        return Check(node.GetStatus());
    }

    /// <summary>
    /// Reports a running node from its status.
    /// </summary>
    internal static HealthCheckResult Check(RaftNodeStatus status)
    {
        var data = new Dictionary<string, object>
        {
            ["node"] = status.Id.ToString(),
            ["role"] = status.Role.ToString(),
            ["term"] = status.Term,
            ["leader"] = status.LeaderId?.ToString() ?? string.Empty,
            ["voters"] = status.Configuration.Voters.Count,
            ["learners"] = status.Configuration.Learners.Count,
            ["commitIndex"] = status.CommitIndex,
            ["appliedIndex"] = status.AppliedIndex,
        };

        if (!status.SplitBootstrapIncarnations.IsEmpty)
        {
            data["splitBootstrapIncarnations"] = string.Join(",", status.SplitBootstrapIncarnations);
            return HealthCheckResult.Unhealthy(
                $"SplitBootstrap: the cluster runs beside other clusters of the same name (incarnations {string.Join(", ", status.SplitBootstrapIncarnations)}) and an operator has to merge them.",
                data: data);
        }

        if (status.Configuration.Voters.IsEmpty)
        {
            return HealthCheckResult.Degraded("The node is still discovering: it belongs to no cluster yet.", data: data);
        }

        if (status.IsDegraded)
        {
            return HealthCheckResult.Degraded(
                "The leader keeps a stale voter, because demoting it would take the voter count below the minimum (MinVoters).",
                data: data);
        }

        if (status.LeaderId is null)
        {
            return HealthCheckResult.Degraded("The node knows no leader: proposals fail until one is elected.", data: data);
        }

        return HealthCheckResult.Healthy(data: data);
    }
}
