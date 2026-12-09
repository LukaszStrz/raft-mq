namespace RaftMq.Tests;

public sealed class ClusterConfigurationTests
{
    private static readonly NodeId A = NodeId.Parse("0000000000000000000000000000000a");
    private static readonly NodeId B = NodeId.Parse("0000000000000000000000000000000b");
    private static readonly NodeId C = NodeId.Parse("0000000000000000000000000000000c");
    private static readonly NodeId D = NodeId.Parse("0000000000000000000000000000000d");

    [Fact]
    public void Holds_sorted_voters_learners_and_tombstones()
    {
        var config = new ClusterConfiguration([C, A], [B], [D]);

        config.Voters.Should().Equal(A, C);
        config.Learners.Should().Equal(B);
        config.Tombstones.Should().Equal(D);
        config.IsVoter(A).Should().BeTrue();
        config.IsVoter(B).Should().BeFalse();
        config.IsLearner(B).Should().BeTrue();
        config.IsMember(B).Should().BeTrue();
        config.IsMember(D).Should().BeFalse();
        config.IsTombstoned(D).Should().BeTrue();
    }

    [Fact]
    public void Rejects_a_node_that_is_both_voter_and_learner()
    {
        var create = () => new ClusterConfiguration([A, B], [B], []);

        create.Should().Throw<ArgumentException>().WithMessage($"*{B}*voter and a learner*");
    }

    [Fact]
    public void Rejects_a_tombstoned_voter()
    {
        var create = () => new ClusterConfiguration([A, B], [], [B]);

        create.Should().Throw<ArgumentException>().WithMessage($"*{B}*tombstoned*voter*");
    }

    [Fact]
    public void Rejects_a_tombstoned_learner()
    {
        var create = () => new ClusterConfiguration([A], [C], [C]);

        create.Should().Throw<ArgumentException>().WithMessage($"*{C}*tombstoned*learner*");
    }

    [Fact]
    public void Rejects_the_all_zero_id()
    {
        var create = () => new ClusterConfiguration([A, default], [], []);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rejects_null_sets()
    {
        var create = () => new ClusterConfiguration(null!, [], []);

        create.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Empty_has_no_nodes()
    {
        ClusterConfiguration.Empty.Voters.Should().BeEmpty();
        ClusterConfiguration.Empty.Learners.Should().BeEmpty();
        ClusterConfiguration.Empty.Tombstones.Should().BeEmpty();
    }

    [Fact]
    public void Has_value_equality()
    {
        var x = new ClusterConfiguration([A, C], [B], [D]);
        var y = new ClusterConfiguration([C, A, A], [B], [D]);
        var z = new ClusterConfiguration([A, C], [], [D]);

        x.Should().Be(y);
        x.GetHashCode().Should().Be(y.GetHashCode());
        x.Should().NotBe(z);
        x.Equals(null).Should().BeFalse();
    }

    [Fact]
    public void Same_ids_in_different_roles_are_not_equal()
    {
        var x = new ClusterConfiguration([A], [B], []);
        var y = new ClusterConfiguration([B], [A], []);

        x.Should().NotBe(y);
    }
}
