using Microsoft.Extensions.Time.Testing;
using RaftMq.Engine;

namespace RaftMq.Tests.Engine;

/// <summary>
/// The client side of sessions (T16): sequences, settlement and the floor each proposal carries.
/// </summary>
public sealed class ProposalClientTests
{
    private static readonly Guid Alice = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void Floor_passes_proposals_with_a_known_outcome_in_sequence_order()
    {
        var client = NewClient();

        client.Begin().Should().Be(new ProposalHeader(new ProposalId(Alice, 1), 0));
        client.Begin().Should().Be(new ProposalHeader(new ProposalId(Alice, 2), 0));
        client.End(2, outcomeKnown: true);
        client.AckedUpTo.Should().Be(0, "1 is still in flight");
        client.IsSettled(2).Should().BeTrue();

        client.End(1, outcomeKnown: true);
        client.AckedUpTo.Should().Be(2);
        client.Begin().Should().Be(new ProposalHeader(new ProposalId(Alice, 3), 2));
    }

    [Fact]
    public void Unknown_outcome_holds_the_floor_until_the_retry_window_passes()
    {
        var client = NewClient();
        client.Begin();
        client.End(1, outcomeKnown: false);

        _time.Advance(Window - TimeSpan.FromMilliseconds(1));
        client.AckedUpTo.Should().Be(0);
        client.IsSettled(1).Should().BeFalse();

        _time.Advance(TimeSpan.FromMilliseconds(1));
        client.AckedUpTo.Should().Be(1);
        client.IsSettled(1).Should().BeTrue();
    }

    [Fact]
    public void Retry_within_the_window_restarts_it_and_carries_the_current_floor()
    {
        var client = NewClient();
        client.Begin();
        client.Begin();
        client.End(1, outcomeKnown: true);
        client.End(2, outcomeKnown: false);
        _time.Advance(Window / 2);

        client.TryRetry(new ProposalId(Alice, 2), out var header).Should().BeTrue();
        header.Should().Be(new ProposalHeader(new ProposalId(Alice, 2), 1));

        _time.Advance(Window * 2);
        client.IsSettled(2).Should().BeFalse("an attempt is in flight");
        client.End(2, outcomeKnown: false);
        _time.Advance(Window / 2);
        client.IsSettled(2).Should().BeFalse("the window counts from the last attempt's end");
        _time.Advance(Window / 2);
        client.IsSettled(2).Should().BeTrue();
    }

    [Fact]
    public void Settled_proposal_cannot_be_retried()
    {
        var client = NewClient();
        client.Begin();
        client.Begin();
        client.End(1, outcomeKnown: true);
        client.End(2, outcomeKnown: false);
        _time.Advance(Window);

        client.TryRetry(new ProposalId(Alice, 1), out _).Should().BeFalse("its outcome was returned");
        client.TryRetry(new ProposalId(Alice, 2), out _).Should().BeFalse("its window passed");
        client.AckedUpTo.Should().Be(2);
    }

    [Fact]
    public void Known_outcome_settles_once_every_attempt_ended()
    {
        var client = NewClient();
        client.Begin();
        client.TryRetry(new ProposalId(Alice, 1), out _).Should().BeTrue();

        client.End(1, outcomeKnown: true);
        client.IsSettled(1).Should().BeFalse("the retry is still in flight");
        client.End(1, outcomeKnown: false);
        client.IsSettled(1).Should().BeTrue("one attempt returned the outcome");
        client.AckedUpTo.Should().Be(1);
    }

    [Fact]
    public void Ids_from_another_client_or_not_issued_yet_are_rejected()
    {
        var client = NewClient();
        client.Begin();

        var foreign = () => client.TryRetry(new ProposalId(Guid.NewGuid(), 1), out _);
        var future = () => client.TryRetry(new ProposalId(Alice, 2), out _);

        foreign.Should().Throw<ArgumentException>();
        future.Should().Throw<ArgumentException>();
    }

    private ProposalClient NewClient() => new(Alice, Window, _time);
}
