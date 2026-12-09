namespace RaftMq.Tests;

public sealed class ExceptionTests
{
    [Fact]
    public void NotLeaderException_carries_the_known_leader()
    {
        var leader = NodeId.New();

        var ex = new NotLeaderException(leader);

        ex.LeaderId.Should().Be(leader);
        ex.Message.Should().Contain(leader.ToString());
        ex.Should().BeAssignableTo<InvalidOperationException>();
    }

    [Fact]
    public void NotLeaderException_without_a_leader_has_no_leader_id()
    {
        new NotLeaderException().LeaderId.Should().BeNull();
        new NotLeaderException((NodeId?)null).Message.Should().Contain("unknown");
        new NotLeaderException("m", new TimeoutException()).InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public void ProposalOutcomeUnknownException_carries_the_proposal()
    {
        var id = new ProposalId(Guid.NewGuid(), 3);
        var cause = new OperationCanceledException();

        var ex = new ProposalOutcomeUnknownException(id, cause);

        ex.ProposalId.Should().Be(id);
        ex.InnerException.Should().BeSameAs(cause);
        ex.Message.Should().Contain(id.ToString());
    }

    [Fact]
    public void ProposalOutcomeUnknownException_standard_constructors_work()
    {
        new ProposalOutcomeUnknownException().ProposalId.Should().BeNull();
        new ProposalOutcomeUnknownException().Message.Should().NotBeNullOrEmpty();
        new ProposalOutcomeUnknownException("m").Message.Should().Be("m");
    }
}
