using System.Collections.Immutable;
using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

public sealed class BootstrapHandshakeTests
{
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1.5);
    private static readonly ImmutableSortedSet<NodeId> Abc = [A, B, C];
    private static readonly ImmutableSortedSet<NodeId> Empty = [];
    private static readonly string Incarnation = RaftNode.IncarnationOf(ThreeVoters);

    [Fact]
    public void Proposes_nothing_until_it_heard_enough_nodes_then_the_lowest_ids()
    {
        var handshake = Create(C);

        Hear(handshake, D);
        handshake.Proposal.Should().BeEmpty();

        Hear(handshake, B);
        handshake.Proposal.Should().Equal(B, C, D);

        Hear(handshake, A);
        handshake.Proposal.Should().Equal(A, B, C);
    }

    [Fact]
    public void Locks_once_every_other_member_proposes_the_same_set()
    {
        var handshake = Create(A);

        Hear(handshake, B, proposed: Abc).Should().Be(BootstrapDecision.None);
        Hear(handshake, C, proposed: [B, C, D]).Should().Be(BootstrapDecision.None);
        var decision = Hear(handshake, C, proposed: Abc);

        decision.Should().BeOfType<LockSet>().Which.Set.Should().Equal(A, B, C);
        handshake.Lock.Should().Equal(A, B, C);
        handshake.IsLockStored.Should().BeFalse();
    }

    [Fact]
    public void Keeps_a_peers_proposed_set_only_if_it_has_the_expected_size()
    {
        var handshake = Create(A);
        var oversized = Enumerable.Range(1, 1000).Select(_ => NodeId.New()).ToImmutableSortedSet();

        Hear(handshake, B, proposed: oversized);
        handshake.ProposedBy(B).Should().BeEmpty("the sender chooses the set's size, and no such set can match");
        Hear(handshake, B, proposed: [A, B]);
        handshake.ProposedBy(B).Should().BeEmpty();

        Hear(handshake, B, proposed: Abc);
        handshake.ProposedBy(B).Should().Equal(A, B, C);
        Hear(handshake, C, proposed: Abc).Should().BeOfType<LockSet>();
    }

    [Fact]
    public void A_node_outside_its_proposal_never_locks()
    {
        var handshake = Create(D);

        Hear(handshake, A, proposed: Abc);
        Hear(handshake, B, proposed: Abc);
        Hear(handshake, C, proposed: Abc).Should().Be(BootstrapDecision.None);

        handshake.Proposal.Should().Equal(A, B, C);
        handshake.Lock.Should().BeNull();
    }

    [Fact]
    public void Commits_once_its_own_lock_is_stored_and_every_member_locked()
    {
        var handshake = Locked(A);

        Hear(handshake, B, proposed: Abc, locked: Abc).Should().Be(BootstrapDecision.None);
        handshake.ObserveLock(C, Abc, T0).Should().Be(BootstrapDecision.None, "its own lock is not stored yet");

        var decision = handshake.LockPersisted(T0);

        var commit = decision.Should().BeOfType<CommitSet>().Subject;
        commit.Set.Should().Equal(A, B, C);
        commit.Incarnation.Should().Be(RaftNode.IncarnationOf(ThreeVoters));
        handshake.IsDone.Should().BeTrue();
        handshake.Tick(T0 + Timeout).Should().Be(BootstrapDecision.None);
    }

    [Fact]
    public void A_lock_on_another_set_does_not_count_toward_commit()
    {
        var handshake = Locked(A);
        handshake.LockPersisted(T0);

        Hear(handshake, B, proposed: Abc, locked: Abc);
        handshake.ObserveLock(C, [A, C, D], T0).Should().Be(BootstrapDecision.None);

        handshake.IsDone.Should().BeFalse();
    }

    [Fact]
    public void A_locked_node_never_changes_its_proposal_or_locks_again()
    {
        var handshake = Locked(B);

        Hear(handshake, A, proposed: [A, B, D]);
        Hear(handshake, D, proposed: [A, B, D]).Should().Be(BootstrapDecision.None);

        handshake.Proposal.Should().Equal(A, B, C);
        handshake.Lock.Should().Equal(A, B, C);
    }

    [Fact]
    public void Keeps_proposing_a_set_a_member_locked_even_when_a_lower_id_appears()
    {
        var handshake = Create(C);
        Hear(handshake, B, proposed: [B, C, D], locked: [B, C, D]);
        Hear(handshake, D, proposed: [B, C, D]);

        Hear(handshake, A, proposed: [A, B, C]);

        handshake.Proposal.Should().Equal(B, C, D);
    }

    [Fact]
    public void Among_several_locked_sets_it_prefers_the_lowest()
    {
        var handshake = Create(C);
        Hear(handshake, D, proposed: [B, C, D], locked: [B, C, D]);
        Hear(handshake, A, proposed: Abc, locked: Abc);

        handshake.Proposal.Should().Equal(A, B, C);
    }

    [Fact]
    public void Ignores_a_lock_on_a_set_it_is_not_in_or_from_a_node_outside_the_set()
    {
        var handshake = Create(C);
        Hear(handshake, A, proposed: [A, B, D], locked: [A, B, D]);
        handshake.ObserveLock(E, Abc, T0);
        Hear(handshake, E);
        Hear(handshake, B);

        handshake.Proposal.Should().Equal(A, B, C);
    }

    [Fact]
    public void Silent_nodes_drop_out_of_the_proposal()
    {
        var handshake = Create(C);
        Hear(handshake, A, at: T0);
        Hear(handshake, D, at: T0 + Expiry);
        Hear(handshake, B, at: T0 + Expiry);
        handshake.Proposal.Should().Equal(A, B, C);

        handshake.Tick(T0 + Expiry + TimeSpan.FromSeconds(1));

        handshake.Proposal.Should().Equal(B, C, D);
    }

    [Fact]
    public void A_silent_locker_is_no_longer_preferred()
    {
        var handshake = Create(C);
        Hear(handshake, B, proposed: [B, C, D], locked: [B, C, D], at: T0);
        Hear(handshake, A, at: T0 + Expiry);
        Hear(handshake, D, at: T0 + Expiry);
        handshake.Proposal.Should().Equal(B, C, D);

        handshake.Tick(T0 + Expiry + TimeSpan.FromSeconds(1));

        handshake.Proposal.Should().Equal(A, C, D);
    }

    [Fact]
    public void Nodes_of_an_existing_cluster_are_not_candidates()
    {
        var handshake = Create(C);
        Hear(handshake, A, incarnation: "other");
        Hear(handshake, B);

        handshake.Proposal.Should().BeEmpty();
    }

    [Fact]
    public void An_unlocked_node_joins_a_leader_of_a_cluster_it_is_not_in()
    {
        var handshake = Create(D);
        Hear(handshake, E, proposed: [C, D, E]);

        var decision = Hear(handshake, A, incarnation: RaftNode.IncarnationOf(ThreeVoters), isLeader: true, incarnationSet: Abc);

        var join = decision.Should().BeOfType<JoinCluster>().Subject;
        join.Set.Should().Equal(A, B, C);
        join.Incarnation.Should().Be(RaftNode.IncarnationOf(ThreeVoters));
        handshake.IsDone.Should().BeTrue();
    }

    [Fact]
    public void Does_not_join_a_follower_a_mismatched_incarnation_or_a_cluster_that_lists_it()
    {
        var handshake = Create(D);
        var incarnation = RaftNode.IncarnationOf(ThreeVoters);

        Hear(handshake, A, incarnation: incarnation, isLeader: false, incarnationSet: Abc).Should().Be(BootstrapDecision.None);
        Hear(handshake, A, incarnation: "forged", isLeader: true, incarnationSet: Abc).Should().Be(BootstrapDecision.None);
        ImmutableSortedSet<NodeId> withD = [A, B, D];
        Hear(handshake, A, incarnation: BootstrapHandshake.IncarnationOf(withD), isLeader: true, incarnationSet: withD).Should().Be(BootstrapDecision.None);

        handshake.IsDone.Should().BeFalse();
    }

    [Fact]
    public void A_locked_node_commits_on_a_leader_of_its_set_but_never_joins_another()
    {
        var handshake = Locked(B);
        handshake.LockPersisted(T0);
        ImmutableSortedSet<NodeId> other = [C, D, E];

        Hear(handshake, D, incarnation: BootstrapHandshake.IncarnationOf(other), isLeader: true, incarnationSet: other)
            .Should().Be(BootstrapDecision.None);
        var decision = Hear(handshake, A, incarnation: RaftNode.IncarnationOf(ThreeVoters), isLeader: true, incarnationSet: Abc);

        decision.Should().BeOfType<CommitSet>().Which.Set.Should().Equal(A, B, C);
    }

    [Fact]
    public void A_lock_not_yet_stored_does_not_commit_on_a_leader()
    {
        var handshake = Locked(B);

        Hear(handshake, A, incarnation: RaftNode.IncarnationOf(ThreeVoters), isLeader: true, incarnationSet: Abc)
            .Should().Be(BootstrapDecision.None);
    }

    [Fact]
    public void Abandons_its_identity_only_once_the_lock_is_older_than_the_timeout()
    {
        var unlocked = Create(A);
        unlocked.AbandonDeadline.Should().Be(DateTimeOffset.MaxValue);
        unlocked.Tick(T0 + TimeSpan.FromHours(1)).Should().Be(BootstrapDecision.None);

        var handshake = Locked(A, at: T0 + TimeSpan.FromSeconds(10));
        handshake.AbandonDeadline.Should().Be(T0 + TimeSpan.FromSeconds(10) + Timeout);
        handshake.Tick(T0 + TimeSpan.FromSeconds(39)).Should().Be(BootstrapDecision.None);

        handshake.Tick(T0 + TimeSpan.FromSeconds(40)).Should().Be(BootstrapDecision.Abandon);
        handshake.IsDone.Should().BeTrue();
    }

    [Fact]
    public void A_node_restarted_with_a_stored_lock_resumes_it()
    {
        var handshake = new BootstrapHandshake(B, 3, Abc, Expiry, TimeSpan.Zero, Timeout, T0);

        handshake.Proposal.Should().Equal(A, B, C);
        handshake.IsLockStored.Should().BeTrue();
        handshake.AbandonDeadline.Should().Be(T0 + Timeout);
        Hear(handshake, A, proposed: Abc, locked: Abc);
        var decision = handshake.ObserveLock(C, Abc, T0);

        decision.Should().BeOfType<CommitSet>();
    }

    [Fact]
    public void One_expected_member_locks_and_commits_alone()
    {
        var handshake = new BootstrapHandshake(A, 1, null, Expiry, TimeSpan.Zero, Timeout, T0);

        handshake.Tick(T0).Should().BeOfType<LockSet>().Which.Set.Should().Equal(A);
        handshake.LockPersisted(T0).Should().BeOfType<CommitSet>();
    }

    [Fact]
    public void Tracks_a_bounded_number_of_nodes()
    {
        var handshake = Create(L);
        for (var i = 0; i < BootstrapHandshake.MaxTrackedNodes + 10; i++)
        {
            Hear(handshake, NodeId.New(), at: T0 + TimeSpan.FromTicks(i));
        }

        handshake.Proposal.Should().HaveCount(3);
    }

    [Fact]
    public void Does_not_lock_within_the_listening_window()
    {
        var handshake = Create(A, Window);

        Hear(handshake, B, proposed: Abc).Should().Be(BootstrapDecision.None);
        Hear(handshake, C, proposed: Abc, at: T0 + Window - TimeSpan.FromTicks(1)).Should().Be(BootstrapDecision.None);
        handshake.Proposal.Should().Equal(A, B, C);
        handshake.Lock.Should().BeNull();

        handshake.Tick(T0 + Window).Should().BeOfType<LockSet>().Which.Set.Should().Equal(A, B, C);
    }

    [Fact]
    public void Waits_while_it_hears_a_follower_of_an_existing_cluster_and_joins_its_leader()
    {
        var handshake = Create(D, Window);
        ImmutableSortedSet<NodeId> own = [D, E, L];
        var at = T0 + Window;

        // B follows the cluster of A, B, C, whose leader is gone: without the wait, D, E and L would form a rival.
        Hear(handshake, B, incarnation: Incarnation, incarnationSet: Abc, at: at);
        Hear(handshake, E, proposed: own, at: at);
        Hear(handshake, L, proposed: own, at: at).Should().Be(BootstrapDecision.None);
        handshake.Tick(at + TimeSpan.FromSeconds(1)).Should().Be(BootstrapDecision.None);
        handshake.Proposal.Should().Equal(D, E, L);
        handshake.Lock.Should().BeNull("a follower of an existing cluster was heard");

        Hear(handshake, B, incarnation: Incarnation, incarnationSet: Abc, at: at + TimeSpan.FromSeconds(2));
        var decision = Hear(handshake, C, incarnation: Incarnation, isLeader: true, incarnationSet: Abc, at: at + TimeSpan.FromSeconds(3));

        decision.Should().BeOfType<JoinCluster>().Which.Set.Should().Equal(A, B, C);
    }

    [Fact]
    public void Locks_once_the_members_it_heard_fall_silent()
    {
        var handshake = Create(D, Window);
        ImmutableSortedSet<NodeId> own = [D, E, L];
        Hear(handshake, B, incarnation: Incarnation, incarnationSet: Abc, at: T0);
        var later = T0 + Expiry;
        Hear(handshake, E, proposed: own, at: later);
        Hear(handshake, L, proposed: own, at: later).Should().Be(BootstrapDecision.None, "B was heard within the peer expiry");

        handshake.Tick(later + TimeSpan.FromTicks(1)).Should().BeOfType<LockSet>().Which.Set.Should().Equal(D, E, L);
    }

    [Fact]
    public void Locks_after_the_timeout_when_members_are_heard_but_no_leader()
    {
        var handshake = Create(D, Window);
        ImmutableSortedSet<NodeId> own = [D, E, L];
        var first = T0 + TimeSpan.FromSeconds(1);
        for (var at = first; at < first + Timeout; at += TimeSpan.FromSeconds(1))
        {
            Hear(handshake, B, incarnation: Incarnation, incarnationSet: Abc, at: at);
            Hear(handshake, E, proposed: own, at: at);
            Hear(handshake, L, proposed: own, at: at).Should().Be(BootstrapDecision.None);
        }

        handshake.Tick(first + Timeout).Should().BeOfType<LockSet>().Which.Set.Should().Equal(D, E, L);
    }

    [Fact]
    public void A_member_heard_again_after_a_silence_starts_a_new_wait()
    {
        var handshake = Create(D, Window);
        ImmutableSortedSet<NodeId> own = [D, E, L];
        Hear(handshake, B, incarnation: Incarnation, incarnationSet: Abc, at: T0);

        // Long after B fell silent and the timeout passed, C of the same cluster is heard.
        var later = T0 + Timeout + Expiry;
        Hear(handshake, C, incarnation: Incarnation, incarnationSet: Abc, at: later);
        Hear(handshake, E, proposed: own, at: later);
        Hear(handshake, L, proposed: own, at: later).Should().Be(BootstrapDecision.None, "a new wait started when C was heard");

        handshake.Tick(later + Expiry).Should().Be(BootstrapDecision.None);
        handshake.Lock.Should().BeNull();
    }

    [Fact]
    public void A_heartbeat_whose_set_does_not_hash_to_its_incarnation_does_not_hold_the_lock()
    {
        var handshake = Create(D, Window);
        ImmutableSortedSet<NodeId> own = [D, E, L];
        var at = T0 + Window;
        Hear(handshake, B, incarnation: "forged", incarnationSet: Abc, at: at);
        Hear(handshake, C, incarnation: Incarnation, incarnationSet: [], at: at);
        Hear(handshake, E, proposed: own, at: at);

        Hear(handshake, L, proposed: own, at: at).Should().BeOfType<LockSet>().Which.Set.Should().Equal(D, E, L);
    }

    [Fact]
    public void Incarnation_is_independent_of_order_and_matches_the_configuration_hash()
    {
        BootstrapHandshake.IncarnationOf([C, A, B]).Should().Be(RaftNode.IncarnationOf(ThreeVoters));
        BootstrapHandshake.IncarnationOf([A, B, D]).Should().NotBe(RaftNode.IncarnationOf(ThreeVoters));
    }

    /// <summary>
    /// A handshake of <paramref name="self"/> started at <see cref="T0"/>. Most tests leave out the
    /// listening window, so that they can lock at once; the gate tests set it.
    /// </summary>
    private static BootstrapHandshake Create(NodeId self, TimeSpan? window = null) => new(self, 3, null, Expiry, window ?? TimeSpan.Zero, Timeout, T0);

    /// <summary>
    /// A handshake of <paramref name="self"/> that just decided to lock A, B, C.
    /// </summary>
    private static BootstrapHandshake Locked(NodeId self, DateTimeOffset? at = null)
    {
        var now = at ?? T0;
        var handshake = Create(self);
        foreach (var other in Abc.Remove(self))
        {
            Hear(handshake, other, proposed: Abc, at: now);
        }

        handshake.Lock.Should().Equal(A, B, C);
        return handshake;
    }

    private static BootstrapDecision Hear(
        BootstrapHandshake handshake,
        NodeId from,
        ImmutableSortedSet<NodeId>? proposed = null,
        ImmutableSortedSet<NodeId>? locked = null,
        string incarnation = "",
        bool isLeader = false,
        ImmutableSortedSet<NodeId>? incarnationSet = null,
        DateTimeOffset? at = null) =>
        handshake.Observe(from, incarnation, isLeader, proposed ?? Empty, locked ?? Empty, incarnationSet ?? Empty, at ?? T0);
}
