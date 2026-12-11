using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using RaftMq.Engine;
using RaftMq.Messages;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// The pieces of split-bootstrap detection: the leader's <see cref="LogEntryKind.Dissolve"/> entry,
/// the applier's decision at its log position, and the replicated state snapshots carry.
/// </summary>
public sealed class SplitBootstrapTests
{
    private const string Other = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void Leader_appends_one_Dissolve_and_takes_no_commands_until_it_commits()
    {
        var (node, now) = Leader();
        node.Step(new LogPersisted(1, 1), now);
        node.Step(Ack(B, 1, 1), now);

        var result = node.Step(new AppendDissolve(Other), now);

        var entry = result.Log!.Entries.Should().ContainSingle().Subject;
        entry.Kind.Should().Be(LogEntryKind.Dissolve);
        DissolvePayload.TryDecode(entry.Payload.Span, out var named).Should().BeTrue();
        named.Should().Be(Other);
        result.Messages.Where(m => m.Body is AppendEntries { Entries.Length: 1 }).Should().NotBeEmpty();
        node.LastDissolveIndex.Should().Be(2);
        node.HasUncommittedDissolve.Should().BeTrue();

        node.Step(new AppendDissolve("another"), now).Log.Should().BeNull("one Dissolve is undecided");
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(1)), now).Log.Should().BeNull("no new commands while it is undecided");

        node.Step(new LogPersisted(2, 1), now);
        var commit = node.Step(Ack(B, 1, 2), now);

        commit.CommitIndex.Should().Be(2);
        node.HasUncommittedDissolve.Should().BeFalse();
        commit.Messages.Where(m => m.Body is AppendEntries { LeaderCommit: 2 }).Select(m => m.To).Should().BeEquivalentTo([B, C], "every member hears of the commit at once");
        node.Step(new Propose(LogEntryKind.Command, CommandPayload(1)), now).Log.Should().NotBeNull();
    }

    [Fact]
    public void Followers_ignore_AppendDissolve_and_nobody_proposes_a_Dissolve()
    {
        var follower = Create(B);
        follower.Step(new AppendDissolve(Other), T0).IsEmpty.Should().BeTrue();

        var (leader, now) = Leader();
        var propose = () => leader.Step(new Propose(LogEntryKind.Dissolve, DissolvePayload.Encode(Other)), now);
        propose.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Truncated_Dissolve_is_forgotten()
    {
        var node = WithLog(B, 1, 1);
        var dissolve = new LogEntry(2, 1, LogEntryKind.Dissolve, T0, DissolvePayload.Encode(Other));
        node.Step(Append(A, 1, prevIndex: 1, prevTerm: 1, leaderCommit: 0, dissolve), T0);
        node.LastDissolveIndex.Should().Be(2);

        node.Step(Append(C, 2, prevIndex: 1, prevTerm: 1, leaderCommit: 0, Entry(2, 2)), T0);

        node.LastDissolveIndex.Should().Be(0);
        node.HasUncommittedDissolve.Should().BeFalse();
    }

    [Fact]
    public async Task Dissolve_with_no_command_before_it_dissolves_and_the_applier_stops_there()
    {
        var decisions = new List<DissolveDecision>();
        var state = new CountingStateMachine();
        await using var applier = new Applier(state, 0, new ClientSessions(Timing.ClientSessionTimeout), NullLogger.Instance, dissolveApplied: decisions.Add);

        applier.Enqueue(new LogEntry(1, 1, LogEntryKind.NoOp, T0, default));
        applier.Enqueue(new LogEntry(2, 1, LogEntryKind.Dissolve, T0, DissolvePayload.Encode(Other)));
        applier.Enqueue(new LogEntry(3, 1, LogEntryKind.Command, T0, CommandPayload(1)));
        await NodeTestKit.EventuallyAsync(() => applier.AppliedIndex == 2, "the applier reaches the Dissolve");
        await Task.Delay(50, TestContext.Current.CancellationToken);

        decisions.Should().Equal(new DissolveDecision(2, Other, Dissolved: true));
        applier.AppliedIndex.Should().Be(2, "nothing after a Dissolve that dissolves the cluster applies");
        state.Applied.Should().BeEmpty();
        applier.SplitState.Should().Be(SplitBootstrapState.Empty);
    }

    [Fact]
    public async Task Dissolve_after_a_command_records_the_split_and_applying_goes_on()
    {
        var decisions = new List<DissolveDecision>();
        var state = new CountingStateMachine();
        await using var applier = new Applier(state, 0, new ClientSessions(Timing.ClientSessionTimeout), NullLogger.Instance, dissolveApplied: decisions.Add);

        applier.Enqueue(new LogEntry(1, 1, LogEntryKind.Command, T0, CommandPayload(1)));
        applier.Enqueue(new LogEntry(2, 1, LogEntryKind.Dissolve, T0, DissolvePayload.Encode(Other)));
        applier.Enqueue(new LogEntry(3, 1, LogEntryKind.Command, T0, CommandPayload(2)));
        await NodeTestKit.EventuallyAsync(() => applier.AppliedIndex == 3, "every entry applies");

        decisions.Should().Equal(new DissolveDecision(2, Other, Dissolved: false));
        state.Applied.Should().HaveCount(2);
        applier.SplitState.CommandApplied.Should().BeTrue();
        applier.SplitState.Recorded.Should().Equal(Other);
    }

    [Fact]
    public void Snapshot_header_carries_the_split_state()
    {
        var split = new SplitBootstrapState(true, ImmutableSortedSet.Create(StringComparer.Ordinal, Other, "ffff"));
        using var data = new MemoryStream();
        SnapshotFormat.WriteHeader(data, new ClientSessions(Timing.ClientSessionTimeout), split);
        data.Write([7]);
        data.Position = 0;

        SnapshotFormat.ReadHeader(data, Timing.ClientSessionTimeout, out var read);

        read.CommandApplied.Should().BeTrue();
        read.Recorded.Should().Equal(Other, "ffff");
        data.ReadByte().Should().Be(7, "the application's snapshot follows the header");
    }

    [Theory]
    [InlineData(new byte[] { 2, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 1, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 1, 0, 0, 0, 9, 0, 0, 0, 1 })]
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 1 })]
    public void Damaged_split_block_is_rejected(byte[] block)
    {
        var read = () => SplitBootstrapState.ReadFrom(block);

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Dissolve_payload_names_one_incarnation()
    {
        DissolvePayload.TryDecode(DissolvePayload.Encode(Other), out var decoded).Should().BeTrue();
        decoded.Should().Be(Other);
        DissolvePayload.TryDecode([], out _).Should().BeFalse();
        DissolvePayload.TryDecode([1], out _).Should().BeFalse();
        DissolvePayload.TryDecode([2, 65], out _).Should().BeFalse();
    }
}
