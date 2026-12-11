using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace RaftMq.IntegrationTests;

/// <summary>
/// The health check and metrics of hosted nodes (T30).
/// </summary>
public sealed class HealthAndTelemetryTests : IAsyncLifetime
{
    private readonly HostedCluster _cluster = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _cluster.DisposeAsync();

    [Fact]
    public async Task Health_is_unhealthy_before_the_host_starts_and_healthy_once_the_node_leads()
    {
        var node = _cluster.Create(options => options.Bootstrap = BootstrapMode.Single, WithHealthCheck);

        (await CheckAsync(node)).Status.Should().Be(HealthStatus.Unhealthy, "no node runs before the host starts");

        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        await HostedCluster.WaitUntilAsync(() => node.Node.IsLeader, "the single node to lead");

        var entry = await CheckAsync(node);
        entry.Status.Should().Be(HealthStatus.Healthy);
        entry.Data.Should().Contain("role", "Leader").And.Contain("node", node.Node.Id.ToString());
    }

    [Fact]
    public async Task Health_is_degraded_while_the_leader_keeps_a_stale_voter_because_of_MinVoters()
    {
        var nodes = await _cluster.StartClusterAsync(3, options => options.LeaveOnShutdown = false, WithHealthCheck);
        var leader = HostedCluster.Leader(nodes)!;
        var follower = nodes.First(node => node != leader);

        // A crash, not a leave: the follower stays a voter but falls silent.
        await follower.StopAsync();
        var cluster = nodes.Where(node => node != follower).ToList();
        await HostedCluster.WaitUntilAsync(() => HostedCluster.Leader(cluster)?.Node.GetStatus().IsDegraded == true, "the leader to report a stale voter it cannot demote");

        var current = HostedCluster.Leader(cluster)!;
        (await CheckAsync(current)).Status.Should().Be(HealthStatus.Degraded);
        current.Node.Configuration.Voters.Should().HaveCount(3, "MinVoters is 3, so the stale voter stays");
    }

    [Fact]
    public async Task Hosted_node_reports_to_the_applications_meter_factory()
    {
        var node = _cluster.Create(options => options.Bootstrap = BootstrapMode.Single, raft => raft.Services.AddMetrics());
        var meters = node.Host.Services.GetRequiredService<IMeterFactory>();
        using var term = new MetricCollector<long>(meters, RaftMqDiagnostics.MeterName, "raftmq.node.term");
        using var duration = new MetricCollector<double>(meters, RaftMqDiagnostics.MeterName, "raftmq.proposal.duration");

        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        await HostedCluster.WaitUntilAsync(() => node.Node.IsLeader, "the single node to lead");
        await node.Node.ProposeAsync(HostedCluster.Set("a", "1"), TestContext.Current.CancellationToken);
        term.RecordObservableInstruments();

        var measurement = term.GetMeasurementSnapshot().Should().ContainSingle().Subject;
        measurement.Value.Should().Be(node.Node.Term);
        measurement.Tags["raftmq.node"].Should().Be(node.Node.Id.ToString());
        measurement.Tags["raftmq.cluster"].Should().Be(_cluster.ClusterName);
        duration.GetMeasurementSnapshot().Should().ContainSingle().Which.Tags["raftmq.proposal.outcome"].Should().Be("applied");
    }

    private static void WithHealthCheck(Hosting.IRaftMqBuilder raft) => raft.Services.AddHealthChecks().AddRaftMqHealthCheck();

    private static async Task<HealthReportEntry> CheckAsync(HostedNode node)
    {
        var report = await node.Host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestContext.Current.CancellationToken);
        return report.Entries["raftmq"];
    }
}
