using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Stale member removal on one state machine: with automatic membership the leader demotes a voter
/// silent for <see cref="RaftTimingOptions.StaleNodeTimeout"/>, removes a learner silent for that
/// long, and never takes the voter count below <see cref="RaftReplicationOptions.MinVoters"/>.
/// </summary>
public sealed class RaftStateMachineStaleTests
{
    private static readonly TimeSpan Stale = Timing.StaleNodeTimeout;

    [Fact]
    public void Silent_voters_are_demoted_and_then_removed_down_to_the_floor()
    {
        var (node, now) = FiveVoterLeader();
        var lowest = node.Configuration.Voters.Count;

        // D and E never answer; B and C keep the leader in quorum.
        now = Run(node, now, (3 * Stale) + Timing.ElectionTimeoutMax, [B, C], c => lowest = Math.Min(lowest, c.Voters.Count));

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [], [D, E]));
        node.CommittedConfiguration.Should().Be(node.Configuration);
        lowest.Should().Be(3);
        node.IsDegraded.Should().BeFalse("the cluster is back at the floor with every voter answering");
        node.Role.Should().Be(RaftRole.Leader);
    }

    [Fact]
    public void Voter_is_demoted_only_after_the_whole_timeout()
    {
        var (node, now) = FiveVoterLeader();
        var start = now;

        now = Run(node, now, Stale - Timing.ElectionTimeoutMin, [B, C, D]);
        node.Configuration.Voters.Should().Contain(E, "E has not been silent for the whole timeout yet");

        Run(node, now, start + Stale + (2 * Timing.HeartbeatInterval) - now, [B, C, D]);
        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C, D], [E], []));
        node.PendingPromotions.Should().Contain(E, "a demoted voter that comes back is promoted again");
    }

    [Fact]
    public void Demoted_learner_gets_a_full_timeout_before_removal()
    {
        var (node, now) = FiveVoterLeader();
        now = Run(node, now, Stale + Timing.ElectionTimeoutMin, [B, C, D]);
        node.Configuration.IsLearner(E).Should().BeTrue();

        now = Run(node, now, Stale - Timing.ElectionTimeoutMax, [B, C, D]);
        node.Configuration.IsLearner(E).Should().BeTrue("its clock started again when it was demoted");

        Run(node, now, 2 * Timing.ElectionTimeoutMax, [B, C, D]);
        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C, D], [], [E]));
    }

    [Fact]
    public void Demoted_voter_that_comes_back_is_promoted_again_and_kept()
    {
        var (node, now) = FiveVoterLeader();
        now = Run(node, now, Stale + Timing.ElectionTimeoutMin, [B, C, D]);
        node.Configuration.IsLearner(E).Should().BeTrue();

        Run(node, now, 2 * Stale, [B, C, D, E]);

        node.Configuration.Should().Be(Five());
    }

    [Fact]
    public void Stale_voter_at_the_floor_stays_and_the_leader_reports_degraded()
    {
        var (node, now) = CommittedLeader();

        now = Run(node, now, 2 * Stale, [B]);

        node.Configuration.Should().Be(ThreeVoters);
        node.IsDegraded.Should().BeTrue();

        Run(node, now, Timing.ElectionTimeoutMax, [B, C]);
        node.IsDegraded.Should().BeFalse("C answers again");
    }

    [Fact]
    public void Floor_counts_the_configured_minimum()
    {
        var (node, now) = FiveVoterLeader(RaftReplicationOptions.Default with { MinVoters = 5 });

        Run(node, now, 2 * Stale, [B, C]);

        node.Configuration.Should().Be(Five());
        node.IsDegraded.Should().BeTrue();
    }

    [Fact]
    public void Discovery_heartbeats_keep_a_member_from_going_stale()
    {
        var (node, now) = FiveVoterLeader();

        Run(node, now, 2 * Stale, [B, C], heard: [D, E]);

        node.Configuration.Should().Be(Five());
    }

    [Fact]
    public void Silent_learner_is_removed()
    {
        var node = Create(A, ThreeVotersOneLearner);
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 1, granted: true), now);
        Commit(node, now);

        Run(node, now, Stale + Timing.ElectionTimeoutMax, [B, C]);

        node.Configuration.Should().Be(new ClusterConfiguration([A, B, C], [], [L]));
    }

    [Fact]
    public void Manual_mode_leader_keeps_silent_members()
    {
        var (node, now) = FiveVoterLeader(RaftReplicationOptions.Default with { AutoMembership = false });

        Run(node, now, 3 * Stale, [B, C]);

        node.Configuration.Should().Be(Five());
        node.IsDegraded.Should().BeFalse();
    }

    [Fact]
    public void New_leader_gives_every_member_a_full_timeout()
    {
        var (node, now) = FiveVoterLeader();
        now = Run(node, now, Stale - Timing.ElectionTimeoutMax, [B, C, D]);

        // A loses leadership to a higher term, then wins it back: E's silence under the old leader
        // does not count.
        node.Step(Heartbeat(B, 2), now);
        node.Role.Should().Be(RaftRole.Follower);
        now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 3, granted: true), now);
        node.Step(Vote(C, 3, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);

        now = Run(node, now, Stale - Timing.ElectionTimeoutMax, [B, C, D]);
        node.Configuration.IsVoter(E).Should().BeTrue();

        Run(node, now, 2 * Timing.ElectionTimeoutMax, [B, C, D]);
        node.Configuration.IsLearner(E).Should().BeTrue();
    }

    /// <summary>
    /// Makes A leader of <see cref="Five"/> in term 1 with its no-op committed.
    /// </summary>
    private static (RaftStateMachine Node, DateTimeOffset Now) FiveVoterLeader(RaftReplicationOptions? replication = null)
    {
        var node = Create(A, Five(), replication: replication);
        var now = node.NextDeadline;
        Campaign(node, now);
        node.Step(Vote(B, 1, granted: true), now);
        node.Step(Vote(C, 1, granted: true), now);
        node.Role.Should().Be(RaftRole.Leader);
        Run(node, now, TimeSpan.Zero, [B, C]);
        node.CommitIndex.Should().Be(1);
        return (node, now);
    }

    /// <summary>
    /// Runs the leader for <paramref name="duration"/>, one heartbeat at a time: its log is
    /// durable, every node in <paramref name="alive"/> acknowledges all of it, the nodes in
    /// <paramref name="heard"/> send discovery heartbeats, and it ticks.
    /// </summary>
    /// <returns>The time the run ended.</returns>
    private static DateTimeOffset Run(
        RaftStateMachine node,
        DateTimeOffset from,
        TimeSpan duration,
        NodeId[] alive,
        Action<ClusterConfiguration>? onStep = null,
        NodeId[]? heard = null)
    {
        var at = from;
        var end = from + duration;
        do
        {
            node.Step(new LogPersisted(node.Log.LastIndex, node.Log.LastTerm), at);
            foreach (var member in alive)
            {
                node.Step(Ack(member, node.CurrentTerm, node.Log.LastIndex), at);
            }

            foreach (var member in heard ?? [])
            {
                node.Step(new NodeHeard(member), at);
            }

            node.Step(Tick.Instance, at);
            onStep?.Invoke(node.Configuration);
            at += Timing.HeartbeatInterval;
        }
        while (at <= end);

        return at;
    }
}
