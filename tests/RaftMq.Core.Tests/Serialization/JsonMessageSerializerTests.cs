using System.Collections.Immutable;
using System.Text;
using RaftMq.Messages;
using RaftMq.Serialization;
using RaftMq.Tests.Messages;

namespace RaftMq.Tests.Serialization;

public sealed class JsonMessageSerializerTests
{
    private const string A = "0123456789abcdef0123456789abcdef";
    private const string B = "fedcba9876543210fedcba9876543210";

    private static readonly NodeId NodeA = NodeId.Parse(A);
    private static readonly NodeId NodeB = NodeId.Parse(B);
    private static readonly JsonMessageSerializer Serializer = JsonMessageSerializer.Default;

    public static TheoryData<MessageBody> RichBodies => new(RichSampleBodies());

    public static TheoryData<MessageBody> SimpleBodies => MessageTypeTests.OneBodyPerType;

    [Fact]
    public void Rich_samples_cover_every_message_type_once()
    {
        RichSampleBodies().Select(b => b.Type).Should().Equal(Enum.GetValues<MessageType>());
    }

    [Theory]
    [MemberData(nameof(RichBodies))]
    [MemberData(nameof(SimpleBodies))]
    public void Every_message_type_round_trips(MessageBody body)
    {
        var envelope = new Envelope(ProtocolVersion.Current, "orders", NodeA, NodeB, 42, "inc-1", body);

        var payload = Serializer.Serialize(envelope);
        var decoded = Serializer.Deserialize(payload);

        decoded.Version.Should().Be(envelope.Version);
        decoded.Cluster.Should().Be("orders");
        decoded.From.Should().Be(NodeA);
        decoded.To.Should().Be(NodeB);
        decoded.Term.Should().Be(42);
        decoded.Incarnation.Should().Be("inc-1");
        decoded.Type.Should().Be(body.Type);
        decoded.Body.Should().BeOfType(body.GetType());

        // Writing the decoded envelope again gives the same bytes, so no field was lost or changed.
        Encoding.UTF8.GetString(Serializer.Serialize(decoded)).Should().Be(Encoding.UTF8.GetString(payload));
    }

    [Fact]
    public void Round_trip_keeps_the_values_of_collections_and_bytes()
    {
        var entries = ImmutableArray.Create(
            new LogEntry(7, 2, LogEntryKind.Command, Timestamp, new byte[] { 1, 2, 3 }),
            new LogEntry(8, 2, LogEntryKind.Configuration, Timestamp.AddSeconds(1), ReadOnlyMemory<byte>.Empty));
        var body = (AppendEntries)RoundTrip(new AppendEntries(6, 2, entries, 6)).Body;

        body.PrevLogIndex.Should().Be(6);
        body.PrevLogTerm.Should().Be(2);
        body.LeaderCommit.Should().Be(6);
        body.Entries.Should().HaveCount(2);
        body.Entries[0].Index.Should().Be(7);
        body.Entries[0].Term.Should().Be(2);
        body.Entries[0].Kind.Should().Be(LogEntryKind.Command);
        body.Entries[0].Timestamp.Should().Be(Timestamp);
        body.Entries[0].Payload.ToArray().Should().Equal(1, 2, 3);
        body.Entries[1].Kind.Should().Be(LogEntryKind.Configuration);
        body.Entries[1].Payload.IsEmpty.Should().BeTrue();

        var snapshot = (InstallSnapshot)RoundTrip(new InstallSnapshot(
            9, 3, new ClusterConfiguration([NodeA], [NodeB], [NodeId.Parse("11111111111111111111111111111111")]), 100, new byte[] { 9, 8 }, true)).Body;
        snapshot.Configuration.Should().Be(new ClusterConfiguration([NodeA], [NodeB], [NodeId.Parse("11111111111111111111111111111111")]));
        snapshot.Data.ToArray().Should().Equal(9, 8);

        var announce = (Announce)RoundTrip(new Announce(
            "1.2.3", Timestamp, ImmutableDictionary<string, string>.Empty.Add("zone", "eu-1"), [NodeA, NodeB])).Body;
        announce.Metadata.Should().Equal(new Dictionary<string, string> { ["zone"] = "eu-1" });
        announce.ProposedSet.Should().Equal(NodeA, NodeB);

        var result = (ForwardProposalResult)RoundTrip(new ForwardProposalResult(
            new ProposalId(ClientId, 5), ForwardProposalStatus.NotLeader, ReadOnlyMemory<byte>.Empty, NodeB)).Body;
        result.ProposalId.Should().Be(new ProposalId(ClientId, 5));
        result.Status.Should().Be(ForwardProposalStatus.NotLeader);
        result.LeaderId.Should().Be(NodeB);
    }

    [Fact]
    public void Writes_the_documented_wire_format()
    {
        var envelope = new Envelope(
            ProtocolVersion.Current,
            "orders",
            NodeA,
            NodeB,
            3,
            "inc",
            new AppendEntries(6, 2, [new LogEntry(7, 2, LogEntryKind.Command, Timestamp, new byte[] { 1, 2, 3 })], 5) { ReadRound = 4 });

        Encoding.UTF8.GetString(Serializer.Serialize(envelope)).Should().Be(
            $$$"""{"v":"1.0","cluster":"orders","from":"{{{A}}}","to":"{{{B}}}","type":"AppendEntries","term":3,"incarnation":"inc","body":{"prevLogIndex":6,"prevLogTerm":2,"leaderCommit":5,"entries":[{"index":7,"term":2,"kind":"Command","timestamp":"2026-12-09T12:00:00+00:00","payload":"AQID"}],"readRound":4}}""");
    }

    [Fact]
    public void Writes_nested_identifiers_and_enums_as_text()
    {
        var envelope = new Envelope(
            ProtocolVersion.Current,
            "c",
            NodeA,
            null,
            0,
            string.Empty,
            new ForwardProposalResult(new ProposalId(ClientId, 5), ForwardProposalStatus.Applied, new byte[] { 255 }, null));

        Encoding.UTF8.GetString(Serializer.Serialize(envelope)).Should().Be(
            $$$"""{"v":"1.0","cluster":"c","from":"{{{A}}}","type":"ForwardProposalResult","term":0,"incarnation":"","body":{"proposalId":{"clientId":"{{{ClientId:D}}}","sequence":5},"status":"Applied","result":"/w==","leaderId":null}}""");
    }

    [Fact]
    public void A_broadcast_has_no_recipient_field_and_reads_back_as_a_broadcast()
    {
        var payload = Serializer.Serialize(new Envelope(ProtocolVersion.Current, "c", NodeA, null, 0, string.Empty, new Leave()));

        Encoding.UTF8.GetString(payload).Should().NotContain("\"to\"");
        Serializer.Deserialize(payload).IsBroadcast.Should().BeTrue();
    }

    [Fact]
    public void Reads_fields_in_any_order_and_ignores_unknown_fields()
    {
        var json = $$$"""{"body":{"voteGranted":true,"preVote":false,"extra":1},"term":4,"to":null,"type":"RequestVoteResult","x":[1,{"y":2}],"incarnation":"i","from":"{{{A}}}","cluster":"c","v":"1.0"}""";

        var envelope = Serializer.Deserialize(Encoding.UTF8.GetBytes(json));

        envelope.IsBroadcast.Should().BeTrue();
        envelope.Term.Should().Be(4);
        envelope.Body.Should().Be(new RequestVoteResult(VoteGranted: true, PreVote: false));
    }

    [Fact]
    public void Reads_the_header_of_a_message_from_another_protocol_version()
    {
        var json = $$$"""{"v":"2.7","cluster":"c","from":"{{{A}}}","type":"SomethingNew","body":[1,2]}""";

        var header = Serializer.ReadHeader(Encoding.UTF8.GetBytes(json));

        header.Should().Be(new EnvelopeHeader(new ProtocolVersion(2, 7), "c", NodeA));
    }

    [Fact]
    public void The_header_reader_stops_before_a_large_body()
    {
        var json = $$$"""{"v":"1.0","cluster":"c","from":"{{{A}}}","body":{ this is never parsed""";

        Serializer.ReadHeader(Encoding.UTF8.GetBytes(json)).From.Should().Be(NodeA);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"v":"1","cluster":"c","from":"A"}""")]
    [InlineData("""{"v":1.0,"cluster":"c","from":"A"}""")]
    [InlineData("""{"v":"1.0","cluster":7,"from":"A"}""")]
    [InlineData("""{"v":"1.0","cluster":"c","from":"00000000000000000000000000000000"}""")]
    [InlineData("""{"v":"1.0","cluster":"c","from":"not-a-node"}""")]
    [InlineData("""{"v":"1.0","v":"1.0","cluster":"c","from":"A"}""")]
    [InlineData("""{"v":"1.0","cluster":"c" """)]
    public void A_payload_without_a_readable_header_is_a_format_error(string json)
    {
        var act = () => Serializer.ReadHeader(Encoding.UTF8.GetBytes(json.Replace("\"A\"", $"\"{A}\"", StringComparison.Ordinal)));

        act.Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData("missing type", """{"v":"1.0","cluster":"c","from":"A","term":1,"incarnation":"","body":{}}""")]
    [InlineData("missing term", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","incarnation":"","body":{}}""")]
    [InlineData("missing incarnation", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"body":{}}""")]
    [InlineData("missing body", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":""}""")]
    [InlineData("empty cluster", """{"v":"1.0","cluster":"","from":"A","type":"Leave","term":1,"incarnation":"","body":{}}""")]
    [InlineData("unknown type", """{"v":"1.0","cluster":"c","from":"A","type":"Bogus","term":1,"incarnation":"","body":{}}""")]
    [InlineData("numeric type", """{"v":"1.0","cluster":"c","from":"A","type":"13","term":1,"incarnation":"","body":{}}""")]
    [InlineData("lowercase type", """{"v":"1.0","cluster":"c","from":"A","type":"leave","term":1,"incarnation":"","body":{}}""")]
    [InlineData("negative term", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":-1,"incarnation":"","body":{}}""")]
    [InlineData("fractional term", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1.5,"incarnation":"","body":{}}""")]
    [InlineData("string term", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":"1","incarnation":"","body":{}}""")]
    [InlineData("null incarnation", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":null,"body":{}}""")]
    [InlineData("zero recipient", """{"v":"1.0","cluster":"c","from":"A","to":"00000000000000000000000000000000","type":"Leave","term":1,"incarnation":"","body":{}}""")]
    [InlineData("duplicate body", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":"","body":{},"body":{}}""")]
    [InlineData("duplicate to", """{"v":"1.0","cluster":"c","from":"A","to":null,"to":null,"type":"Leave","term":1,"incarnation":"","body":{}}""")]
    [InlineData("null body", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":"","body":null}""")]
    [InlineData("array body", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":"","body":[]}""")]
    [InlineData("trailing data", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":"","body":{}} {}""")]
    [InlineData("missing body field", """{"v":"1.0","cluster":"c","from":"A","type":"RequestVoteResult","term":1,"incarnation":"","body":{"voteGranted":true}}""")]
    [InlineData("wrong body field type", """{"v":"1.0","cluster":"c","from":"A","type":"RequestVoteResult","term":1,"incarnation":"","body":{"voteGranted":1,"preVote":false}}""")]
    [InlineData("null collection", """{"v":"1.0","cluster":"c","from":"A","type":"BootstrapLock","term":1,"incarnation":"","body":{"set":null}}""")]
    [InlineData("bad node id in a set", """{"v":"1.0","cluster":"c","from":"A","type":"BootstrapLock","term":1,"incarnation":"","body":{"set":["nope"]}}""")]
    [InlineData("numeric enum", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposalResult","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":1},"status":1,"result":"","leaderId":null}}""")]
    [InlineData("undefined enum name", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposalResult","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":1},"status":"Maybe","result":"","leaderId":null}}""")]
    [InlineData("bad guid", """{"v":"1.0","cluster":"c","from":"A","type":"ReadIndex","term":1,"incarnation":"","body":{"requestId":"nope"}}""")]
    [InlineData("zero proposal sequence", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposal","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":0},"ackedUpTo":0,"command":""}}""")]
    [InlineData("proposal id without sequence", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposal","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f"},"ackedUpTo":0,"command":""}}""")]
    [InlineData("proposal id with string sequence", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposal","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":"1"},"ackedUpTo":0,"command":""}}""")]
    [InlineData("bad base64", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposal","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":1},"ackedUpTo":0,"command":"!!"}}""")]
    [InlineData("invalid log entry", """{"v":"1.0","cluster":"c","from":"A","type":"AppendEntries","term":1,"incarnation":"","body":{"prevLogIndex":0,"prevLogTerm":0,"entries":[{"index":0,"term":1,"kind":"NoOp","timestamp":"2026-12-09T12:00:00+00:00","payload":""}],"leaderCommit":0}}""")]
    [InlineData("invalid configuration", """{"v":"1.0","cluster":"c","from":"A","type":"InstallSnapshot","term":1,"incarnation":"","body":{"lastIncludedIndex":1,"lastIncludedTerm":1,"configuration":{"voters":["A"],"learners":["A"],"tombstones":[]},"offset":0,"data":"","done":true}}""")]
    [InlineData("configuration without tombstones", """{"v":"1.0","cluster":"c","from":"A","type":"InstallSnapshot","term":1,"incarnation":"","body":{"lastIncludedIndex":1,"lastIncludedTerm":1,"configuration":{"voters":["A"],"learners":[]},"offset":0,"data":"","done":true}}""")]
    [InlineData("duplicate body field", """{"v":"1.0","cluster":"c","from":"A","type":"RequestVoteResult","term":1,"incarnation":"","body":{"voteGranted":true,"preVote":false,"voteGranted":false}}""")]
    [InlineData("duplicate clientId", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposal","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":1},"ackedUpTo":0,"command":""}}""")]
    [InlineData("duplicate sequence", """{"v":"1.0","cluster":"c","from":"A","type":"ForwardProposal","term":1,"incarnation":"","body":{"proposalId":{"clientId":"5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f","sequence":1,"sequence":2},"ackedUpTo":0,"command":""}}""")]
    [InlineData("duplicate voters", """{"v":"1.0","cluster":"c","from":"A","type":"InstallSnapshot","term":1,"incarnation":"","body":{"lastIncludedIndex":1,"lastIncludedTerm":1,"configuration":{"voters":[],"voters":["A"],"learners":[],"tombstones":[]},"offset":0,"data":"","done":true}}""")]
    [InlineData("duplicate learners", """{"v":"1.0","cluster":"c","from":"A","type":"InstallSnapshot","term":1,"incarnation":"","body":{"lastIncludedIndex":1,"lastIncludedTerm":1,"configuration":{"voters":["A"],"learners":[],"learners":[],"tombstones":[]},"offset":0,"data":"","done":true}}""")]
    [InlineData("duplicate tombstones", """{"v":"1.0","cluster":"c","from":"A","type":"InstallSnapshot","term":1,"incarnation":"","body":{"lastIncludedIndex":1,"lastIncludedTerm":1,"configuration":{"voters":["A"],"learners":[],"tombstones":[],"tombstones":[]},"offset":0,"data":"","done":true}}""")]
    [InlineData("duplicate log entry field", """{"v":"1.0","cluster":"c","from":"A","type":"AppendEntries","term":1,"incarnation":"","body":{"prevLogIndex":0,"prevLogTerm":0,"entries":[{"index":1,"index":2,"term":1,"kind":"NoOp","timestamp":"2026-12-09T12:00:00+00:00","payload":""}],"leaderCommit":0}}""")]
    [InlineData("duplicate metadata key", """{"v":"1.0","cluster":"c","from":"A","type":"Announce","term":1,"incarnation":"","body":{"libraryVersion":"1","startedAt":"2026-12-09T12:00:00+00:00","metadata":{"k":"a","k":"b"},"proposedSet":[]}}""")]
    [InlineData("deep nesting", """{"v":"1.0","cluster":"c","from":"A","type":"Leave","term":1,"incarnation":"","body":{"x":[[[[[[[[[[[[[[[[[[[[1]]]]]]]]]]]]]]]]]]]}}""")]
    public void A_malformed_envelope_is_a_format_error(string because, string json)
    {
        var act = () => Serializer.Deserialize(Encoding.UTF8.GetBytes(json.Replace("\"A\"", $"\"{A}\"", StringComparison.Ordinal)));

        act.Should().Throw<FormatException>(because);
    }

    [Fact]
    public void Serialize_rejects_null()
    {
        var act = () => Serializer.Serialize(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private static readonly DateTimeOffset Timestamp = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid ClientId = Guid.Parse("5f0f4c8e-8d2c-4a3c-9a0a-6a1b2c3d4e5f");

    private static Envelope RoundTrip(MessageBody body) =>
        Serializer.Deserialize(Serializer.Serialize(new Envelope(ProtocolVersion.Current, "c", NodeA, NodeB, 1, "i", body)));

    private static IEnumerable<MessageBody> RichSampleBodies()
    {
        ImmutableSortedSet<NodeId> set = [NodeA, NodeB];
        var configuration = new ClusterConfiguration([NodeA], [NodeB], []);
        var proposal = new ProposalId(ClientId, long.MaxValue);
        byte[] bytes = [0, 1, 2, 254, 255];

        yield return new RequestVote(long.MaxValue, 9, PreVote: false, LeadershipTransfer: true);
        yield return new RequestVoteResult(VoteGranted: false, PreVote: true);
        yield return new AppendEntries(
            10,
            3,
            [
                new LogEntry(11, 3, LogEntryKind.Command, Timestamp, bytes),
                new LogEntry(12, 3, LogEntryKind.Session, Timestamp.ToOffset(TimeSpan.FromHours(2)), bytes),
                new LogEntry(13, 4, LogEntryKind.Dissolve, Timestamp, ReadOnlyMemory<byte>.Empty),
            ],
            9)
        { ReadRound = long.MaxValue };
        yield return new AppendEntriesResult(Success: false, MatchIndex: 0, ConflictIndex: 4, ConflictTerm: 2) { ReadRound = 3 };
        yield return new InstallSnapshot(100, 7, configuration, 1024, bytes, Done: false);
        yield return new InstallSnapshotResult(100, 2048, Done: true);
        yield return new TimeoutNow();
        yield return new ReadIndex(ClientId);
        yield return new ReadIndexResult(ClientId, Success: true, CommitIndex: 77);
        yield return new ForwardProposal(proposal, AckedUpTo: long.MaxValue - 1, bytes);
        yield return new ForwardProposalResult(proposal, ForwardProposalStatus.Rejected, bytes, LeaderId: NodeA);
        yield return new Announce(
            "1.0.0-preview.1",
            Timestamp.ToOffset(TimeSpan.FromHours(-5)),
            ImmutableDictionary<string, string>.Empty.Add("host", "n1").Add("zone", "ünïcödé \"quoted\""),
            set);
        yield return new Heartbeat(IsLeader: true, set, [NodeA], []);
        yield return new Leave();
        yield return new BootstrapLock(set);
        yield return new Removed();
    }
}
