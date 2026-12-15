using System.Text;
using RaftMq.Engine;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// <see cref="IRaftNode.ReadLogAsync"/>: each node's own log, as a dashboard shows it.
/// </summary>
public sealed class ReadLogTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly ClusterConfiguration OneVoter = new([A], [], []);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reads_commands_as_the_state_machine_sees_them_with_their_proposal_ids()
    {
        await using var kit = new NodeTestKit();
        var node = await StartLeaderAsync(kit);
        await ProposeAsync(kit, node, KeyValueStateMachine.SetCommand("k", "v"u8));
        await ProposeAsync(kit, node, KeyValueStateMachine.DeleteCommand("k"));

        var page = await ReadAsync(kit, node, 1, 100);

        page.SnapshotIndex.Should().Be(0);
        page.SnapshotTerm.Should().Be(0);
        page.LastIndex.Should().Be(node.GetStatus().LastLogIndex);
        page.CommitIndex.Should().Be(page.LastIndex, "a single voter commits every entry it holds");
        page.Entries.Select(e => e.Entry.Index).Should().BeInAscendingOrder().And.StartWith(1L);
        page.Entries[0].Entry.Kind.Should().Be(LogEntryKind.NoOp, "a new leader starts its term with a no-op");

        var commands = page.Entries.Where(e => e.Entry.Kind == LogEntryKind.Command).ToList();
        commands.Should().HaveCount(2);
        commands[0].Entry.Payload.ToArray().Should().Equal(KeyValueStateMachine.SetCommand("k", "v"u8), "the engine's session header is stripped");
        commands[1].Entry.Payload.ToArray().Should().Equal(KeyValueStateMachine.DeleteCommand("k"));
        commands.Should().AllSatisfy(c =>
        {
            c.ProposalId.Should().NotBeNull();
            c.Configuration.Should().BeNull();
            c.Entry.Term.Should().Be(node.Term);
        });
        commands[1].ProposalId!.Value.Sequence.Should().BeGreaterThan(commands[0].ProposalId!.Value.Sequence);
    }

    [Fact]
    public async Task Reads_a_page_and_nothing_past_the_end()
    {
        await using var kit = new NodeTestKit();
        var node = await StartLeaderAsync(kit);
        for (var i = 0; i < 5; i++)
        {
            await ProposeAsync(kit, node, KeyValueStateMachine.SetCommand($"k{i}", "v"u8));
        }

        var page = await ReadAsync(kit, node, 2, 3);
        page.Entries.Select(e => e.Entry.Index).Should().Equal(2, 3, 4);

        var end = await ReadAsync(kit, node, page.LastIndex + 1, 10);
        end.Entries.Should().BeEmpty();
        end.LastIndex.Should().Be(page.LastIndex);
    }

    [Fact]
    public async Task Membership_change_shows_its_configuration()
    {
        await using var kit = new NodeTestKit();
        var (leader, _) = await RaftNodeMembershipTests.StartClusterAsync(kit, seed: 3, b => b.WithAutoMembership(false));
        await kit.StartAsync(D, ThreeVoters, seed: 40, configure: b => b.WithAutoMembership(false));
        var add = leader.AddMemberAsync(D, Ct);
        await kit.RunUntilAsync(() => add.IsCompleted, Limit, "the joiner is added");
        await add;

        var page = await ReadAsync(kit, leader, 1, 100);

        var configurations = page.Entries.Where(e => e.Entry.Kind == LogEntryKind.Configuration).ToList();
        configurations.Should().NotBeEmpty();
        configurations.Should().AllSatisfy(c => c.Configuration.Should().NotBeNull());
        configurations[^1].Configuration.Should().Be(new ClusterConfiguration([A, B, C, D], [], []));
        page.Entries.Where(e => e.Entry.Kind != LogEntryKind.Configuration).Should().AllSatisfy(e => e.Configuration.Should().BeNull());
    }

    [Fact]
    public async Task Read_from_before_the_snapshot_starts_right_after_it()
    {
        await using var kit = new NodeTestKit();
        var node = await kit.StartAsync(A, OneVoter, configure: b => b.WithReplication(new RaftReplicationOptions { SnapshotThresholdEntries = 5 }));
        await kit.RunUntilAsync(() => node.IsLeader, Limit, "the single voter leads");
        for (var i = 0; i < 8; i++)
        {
            await ProposeAsync(kit, node, KeyValueStateMachine.SetCommand($"k{i}", Encoding.UTF8.GetBytes("v")));
        }

        await kit.RunUntilAsync(() => node.LogBaseIndex > 0, Limit, "the node takes a snapshot and compacts its log");

        var page = await ReadAsync(kit, node, 1, 100);

        page.SnapshotIndex.Should().Be(node.LogBaseIndex);
        page.SnapshotTerm.Should().Be(node.Term);
        page.Entries.Select(e => e.Entry.Index).Should().Equal(Enumerable.Range((int)page.SnapshotIndex + 1, (int)(page.LastIndex - page.SnapshotIndex)).Select(i => (long)i));
    }

    [Fact]
    public async Task Rejects_bad_arguments_and_fails_on_a_stopped_node()
    {
        await using var kit = new NodeTestKit();
        var node = await StartLeaderAsync(kit);

        await node.Invoking(n => n.ReadLogAsync(0, 10, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await node.Invoking(n => n.ReadLogAsync(1, 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();

        await kit.StopAsync(node);
        await node.Invoking(n => n.ReadLogAsync(1, 10, Ct)).Should().ThrowAsync<ObjectDisposedException>();
    }

    private static async Task<RaftNode> StartLeaderAsync(NodeTestKit kit)
    {
        var node = await kit.StartAsync(A, OneVoter);
        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, Limit, "the single voter elects itself and commits its no-op");
        return node;
    }

    private static async Task ProposeAsync(NodeTestKit kit, RaftNode node, byte[] command)
    {
        var proposal = node.ProposeAsync(command, Ct);
        await kit.RunUntilAsync(() => proposal.IsCompleted, Limit, "the proposal completes");
        await proposal;
    }

    private static async Task<RaftLogPage> ReadAsync(NodeTestKit kit, RaftNode node, long fromIndex, int maxCount)
    {
        var read = node.ReadLogAsync(fromIndex, maxCount, Ct);
        await kit.RunUntilAsync(() => read.IsCompleted, Limit, "the loop answers the read");
        return await read;
    }
}
