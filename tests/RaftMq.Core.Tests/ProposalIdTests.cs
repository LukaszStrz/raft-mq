namespace RaftMq.Tests;

public sealed class ProposalIdTests
{
    private static readonly Guid Client = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void Has_value_semantics()
    {
        var a = new ProposalId(Client, 7);
        var b = new ProposalId(Client, 7);

        a.Should().Be(b);
        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        (a != new ProposalId(Client, 8)).Should().BeTrue();
        (a != new ProposalId(Guid.NewGuid(), 7)).Should().BeTrue();
    }

    [Fact]
    public void Exposes_client_and_sequence()
    {
        var id = new ProposalId(Client, 42);

        id.ClientId.Should().Be(Client);
        id.Sequence.Should().Be(42);
        id.ToString().Should().Be("11111111222233334444555555555555/42");
    }

    [Fact]
    public void Rejects_an_empty_client_id()
    {
        var create = () => new ProposalId(Guid.Empty, 1);

        create.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Rejects_a_sequence_below_one(long sequence)
    {
        var create = () => new ProposalId(Client, sequence);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }
}
