using System.Collections.Immutable;
using RaftMq.Messages;

namespace RaftMq.Tests.Messages;

public sealed class MessageTypeTests
{
    // The complete V1 list from the spec's envelope table, in spec order.
    private static readonly string[] SpecMessageTypes =
    [
        "RequestVote", "RequestVoteResult", "AppendEntries", "AppendEntriesResult",
        "InstallSnapshot", "InstallSnapshotResult", "TimeoutNow", "ReadIndex", "ReadIndexResult",
        "ForwardProposal", "ForwardProposalResult",
        "Announce", "Heartbeat", "Leave", "BootstrapLock", "Removed",
    ];

    public static TheoryData<MessageBody> OneBodyPerType => new(SampleBodies());

    [Fact]
    public void Message_types_are_exactly_the_spec_list()
    {
        Enum.GetNames<MessageType>().Should().Equal(SpecMessageTypes);
    }

    [Fact]
    public void Every_message_type_has_exactly_one_body_type_of_the_same_name()
    {
        var bodyTypes = typeof(MessageBody).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(MessageBody)))
            .ToList();

        bodyTypes.Should().OnlyContain(t => t.IsSealed && t.IsPublic);
        bodyTypes.Select(t => t.Name).Should().BeEquivalentTo(SpecMessageTypes);
    }

    [Fact]
    public void Sample_bodies_cover_every_message_type_once()
    {
        SampleBodies().Select(b => b.Type).Should().Equal(Enum.GetValues<MessageType>());
    }

    [Theory]
    [MemberData(nameof(OneBodyPerType))]
    public void Body_type_matches_its_class_name(MessageBody body)
    {
        body.Type.ToString().Should().Be(body.GetType().Name);
    }

    internal static IEnumerable<MessageBody> SampleBodies()
    {
        var a = NodeId.New();
        var b = NodeId.New();
        var set = ImmutableSortedSet.Create(a, b);
        var proposal = new ProposalId(Guid.NewGuid(), 3);
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

        yield return new RequestVote(LastLogIndex: 7, LastLogTerm: 2, PreVote: true, LeadershipTransfer: false);
        yield return new RequestVoteResult(VoteGranted: true, PreVote: true);
        yield return new AppendEntries(6, 2, [new LogEntry(7, 2, LogEntryKind.NoOp, now, ReadOnlyMemory<byte>.Empty)], 6);
        yield return new AppendEntriesResult(Success: true, MatchIndex: 7, ConflictIndex: 0, ConflictTerm: 0);
        yield return new InstallSnapshot(100, 4, new ClusterConfiguration(set, [], []), Offset: 0, Data: new byte[] { 1, 2 }, Done: false);
        yield return new InstallSnapshotResult(100, NextOffset: 2, Done: false);
        yield return new TimeoutNow();
        yield return new ReadIndex(Guid.NewGuid());
        yield return new ReadIndexResult(Guid.NewGuid(), Success: true, CommitIndex: 42);
        yield return new ForwardProposal(proposal, AckedUpTo: 2, Command: new byte[] { 9 });
        yield return new ForwardProposalResult(proposal, ForwardProposalStatus.NotLeader, ReadOnlyMemory<byte>.Empty, a);
        yield return new Announce("0.1.0", now, ImmutableDictionary<string, string>.Empty.Add("zone", "a"), set);
        yield return new Heartbeat(IsLeader: false, set, set, []);
        yield return new Leave();
        yield return new BootstrapLock(set);
        yield return new Removed();
    }
}
