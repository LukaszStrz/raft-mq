using System.Collections.Immutable;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RaftMq.Hosting;

namespace RaftMq.Tests.Hosting;

/// <summary>
/// How the health check maps a node's status (T30).
/// </summary>
public sealed class RaftMqHealthCheckTests
{
    private static readonly NodeId A = NodeId.New();
    private static readonly NodeId B = NodeId.New();
    private static readonly NodeId C = NodeId.New();
    private static readonly ClusterConfiguration ThreeVoters = new([A, B, C], [], []);

    [Fact]
    public void A_member_that_knows_its_leader_is_healthy()
    {
        var result = RaftMqHealthCheck.Check(Status(RaftRole.Follower, leader: B));

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Data.Should().Contain("role", "Follower").And.Contain("leader", B.ToString()).And.Contain("voters", 3);
    }

    [Fact]
    public void A_leader_below_MinVoters_is_degraded()
    {
        var result = RaftMqHealthCheck.Check(Degraded(Status(RaftRole.Leader, leader: A)));

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("MinVoters");
    }

    [Fact]
    public void A_node_without_a_leader_is_degraded()
    {
        var result = RaftMqHealthCheck.Check(Status(RaftRole.Candidate, leader: null));

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("no leader");
    }

    [Fact]
    public void A_discovering_node_is_degraded()
    {
        var result = RaftMqHealthCheck.Check(Status(RaftRole.Follower, leader: null, configuration: ClusterConfiguration.Empty));

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("discovering");
    }

    [Fact]
    public void A_cluster_left_beside_another_by_a_split_bootstrap_is_unhealthy()
    {
        var status = Degraded(Status(RaftRole.Leader, leader: A, split: ["0011", "ffee"]));

        var result = RaftMqHealthCheck.Check(status);

        result.Status.Should().Be(HealthStatus.Unhealthy, "a split outranks a degraded leader");
        result.Description.Should().StartWith("SplitBootstrap").And.Contain("0011, ffee");
        result.Data.Should().Contain("splitBootstrapIncarnations", "0011,ffee");
    }

    private static RaftNodeStatus Status(RaftRole role, NodeId? leader, ClusterConfiguration? configuration = null, string[]? split = null) =>
        new(A, role, 3, leader, configuration ?? ThreeVoters, 10, 9, 8, [.. split ?? []]);

    private static RaftNodeStatus Degraded(RaftNodeStatus status) =>
        new(status.Id, status.Role, status.Term, status.LeaderId, status.Configuration, status.LastLogIndex, status.CommitIndex, status.AppliedIndex, status.SplitBootstrapIncarnations)
        {
            IsDegraded = true,
        };
}
