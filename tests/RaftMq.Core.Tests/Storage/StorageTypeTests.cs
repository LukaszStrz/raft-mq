using RaftMq.Storage;

namespace RaftMq.Tests.Storage;

public sealed class StorageTypeTests
{
    [Fact]
    public void Snapshot_metadata_holds_its_fields_and_compares_by_value()
    {
        var configuration = new ClusterConfiguration([NodeId.New()], [], []);

        var metadata = new SnapshotMetadata(7, 3, configuration);

        metadata.LastIncludedIndex.Should().Be(7);
        metadata.LastIncludedTerm.Should().Be(3);
        metadata.Configuration.Should().BeSameAs(configuration);
        metadata.Should().Be(new SnapshotMetadata(7, 3, new ClusterConfiguration(configuration.Voters, [], [])));
        metadata.Should().NotBe(new SnapshotMetadata(7, 4, configuration));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Snapshot_metadata_rejects_index_or_term_below_one(long index, long term)
    {
        var create = () => new SnapshotMetadata(index, term, ClusterConfiguration.Empty);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Snapshot_metadata_rejects_a_null_configuration()
    {
        var create = () => new SnapshotMetadata(1, 1, null!);

        create.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Persisted_configuration_holds_its_fields_and_compares_by_value()
    {
        var configuration = new ClusterConfiguration([NodeId.New()], [], []);

        var persisted = new PersistedConfiguration("abc", configuration);

        persisted.Incarnation.Should().Be("abc");
        persisted.Configuration.Should().BeSameAs(configuration);
        persisted.Should().Be(new PersistedConfiguration("abc", new ClusterConfiguration(configuration.Voters, [], [])));
        persisted.Should().NotBe(new PersistedConfiguration("abd", configuration));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Persisted_configuration_rejects_an_empty_incarnation(string incarnation)
    {
        var create = () => new PersistedConfiguration(incarnation, ClusterConfiguration.Empty);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Persisted_configuration_rejects_nulls()
    {
        var nullIncarnation = () => new PersistedConfiguration(null!, ClusterConfiguration.Empty);
        var nullConfiguration = () => new PersistedConfiguration("abc", null!);

        nullIncarnation.Should().Throw<ArgumentNullException>();
        nullConfiguration.Should().Throw<ArgumentNullException>();
    }
}
