using RaftMq.Messages;

namespace RaftMq.Tests.Messages;

public sealed class EnvelopeTests
{
    private static readonly NodeId From = NodeId.New();
    private static readonly NodeId To = NodeId.New();

    [Fact]
    public void Holds_its_fields_and_takes_the_type_from_the_body()
    {
        var body = new RequestVote(5, 2, PreVote: true, LeadershipTransfer: false);

        var envelope = new Envelope(ProtocolVersion.Current, "orders", From, To, 3, "abc", body);

        envelope.Version.Should().Be(new ProtocolVersion(1, 0));
        envelope.Cluster.Should().Be("orders");
        envelope.From.Should().Be(From);
        envelope.To.Should().Be(To);
        envelope.IsBroadcast.Should().BeFalse();
        envelope.Term.Should().Be(3);
        envelope.Incarnation.Should().Be("abc");
        envelope.Body.Should().BeSameAs(body);
        envelope.Type.Should().Be(MessageType.RequestVote);
    }

    [Theory]
    [MemberData(nameof(MessageTypeTests.OneBodyPerType), MemberType = typeof(MessageTypeTests))]
    public void Type_always_matches_the_body(MessageBody body)
    {
        new Envelope(ProtocolVersion.Current, "c", From, null, 0, string.Empty, body).Type.Should().Be(body.Type);
    }

    [Fact]
    public void A_null_recipient_is_a_broadcast_and_an_empty_incarnation_means_discovering()
    {
        var envelope = new Envelope(ProtocolVersion.Current, "orders", From, null, 0, string.Empty, new Leave());

        envelope.IsBroadcast.Should().BeTrue();
        envelope.To.Should().BeNull();
        envelope.Incarnation.Should().BeEmpty();
    }

    [Fact]
    public void Rejects_an_empty_cluster_name()
    {
        var create = () => new Envelope(ProtocolVersion.Current, string.Empty, From, null, 0, string.Empty, new Leave());

        create.Should().Throw<ArgumentException>().WithParameterName("cluster");
    }

    [Fact]
    public void Rejects_default_node_ids()
    {
        var badFrom = () => new Envelope(ProtocolVersion.Current, "c", default, null, 0, string.Empty, new Leave());
        var badTo = () => new Envelope(ProtocolVersion.Current, "c", From, default(NodeId), 0, string.Empty, new Leave());

        badFrom.Should().Throw<ArgumentException>().WithParameterName("from");
        badTo.Should().Throw<ArgumentException>().WithParameterName("to");
    }

    [Fact]
    public void Rejects_a_negative_term()
    {
        var create = () => new Envelope(ProtocolVersion.Current, "c", From, null, -1, string.Empty, new Leave());

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("term");
    }

    [Fact]
    public void Rejects_null_incarnation_or_body()
    {
        var nullIncarnation = () => new Envelope(ProtocolVersion.Current, "c", From, null, 0, null!, new Leave());
        var nullBody = () => new Envelope(ProtocolVersion.Current, "c", From, null, 0, string.Empty, null!);

        nullIncarnation.Should().Throw<ArgumentNullException>().WithParameterName("incarnation");
        nullBody.Should().Throw<ArgumentNullException>().WithParameterName("body");
    }
}
