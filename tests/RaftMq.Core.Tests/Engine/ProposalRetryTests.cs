using System.Text;
using RaftMq.Engine;
using RaftMq.Messages;
using RaftMq.Storage;
using static RaftMq.Tests.Engine.EngineTestKit;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Settlement and retries on running nodes (T16): a retry with the same id gets the first apply's
/// result, an abandoned proposal settles after the retry window and is then skipped, and settled
/// or foreign ids cannot be retried.
/// </summary>
public sealed class ProposalRetryTests
{
    private static readonly ClusterConfiguration OneVoter = new([A], [], []);
    private static readonly string OneVoterIncarnation = RaftNode.IncarnationOf(OneVoter);
    private static readonly string ThreeVotersIncarnation = RaftNode.IncarnationOf(ThreeVoters);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    // Shorter than the shortest election timeout, so that a follower waiting it out keeps its leader.
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task Retry_within_the_window_returns_the_cached_result_without_applying_again()
    {
        await using var kit = new NodeTestKit();
        var state = new CountingStateMachine();
        var storage = new GatedStorage();
        var leader = await StartSingleAsync(kit, state, storage);

        storage.Block();
        using var cancel = new CancellationTokenSource();
        var first = leader.ProposeAsync("x"u8.ToArray(), cancel.Token);
        await cancel.CancelAsync();
        var unknown = (await first.Awaiting(t => t).Should().ThrowAsync<ProposalOutcomeUnknownException>()).Which;
        unknown.ProposalId.Should().NotBeNull("the caller needs the id to retry");
        storage.Release();
        await kit.RunUntilAsync(() => leader.AppliedIndex == 2, Limit, "the first attempt still commits and applies");

        var retry = leader.ProposeAsync("x"u8.ToArray(), unknown.ProposalId!.Value, TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => retry.IsCompleted, Limit, "the retry completes");

        Encoding.UTF8.GetString((await retry).Span).Should().Be("x#1", "the retry gets the result of the first apply");
        state.Applied.Should().Equal(["x"], "the command applies once");
        leader.AppliedIndex.Should().Be(3, "the retry's entry is in the log, and skipped as a duplicate");
    }

    [Fact]
    public async Task Proposal_whose_result_was_returned_cannot_be_retried()
    {
        await using var kit = new NodeTestKit();
        var state = new CountingStateMachine();
        var storage = new GatedStorage();
        var leader = await StartSingleAsync(kit, state, storage);
        storage.Block();
        using var cancel = new CancellationTokenSource();
        var first = leader.ProposeAsync("x"u8.ToArray(), cancel.Token);
        await cancel.CancelAsync();
        var id = (await first.Awaiting(t => t).Should().ThrowAsync<ProposalOutcomeUnknownException>()).Which.ProposalId!.Value;
        storage.Release();

        var retry = leader.ProposeAsync("x"u8.ToArray(), id, TestContext.Current.CancellationToken);
        await kit.RunUntilAsync(() => retry.IsCompleted, Limit, "the retry completes");
        await retry;
        var again = leader.ProposeAsync("x"u8.ToArray(), id, TestContext.Current.CancellationToken);

        var settled = (await again.Awaiting(t => t).Should().ThrowAsync<ProposalOutcomeUnknownException>()).Which;
        settled.ProposalId.Should().BeNull("retrying a settled proposal is not safe any more");
        state.Applied.Should().Equal(["x"]);
    }

    [Fact]
    public async Task Retry_with_an_id_this_node_did_not_issue_is_rejected()
    {
        await using var kit = new NodeTestKit();
        var leader = await StartSingleAsync(kit, new CountingStateMachine(), new GatedStorage());

        var act = () => leader.ProposeAsync("x"u8.ToArray(), new ProposalId(Guid.NewGuid(), 1), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Abandoned_proposal_settles_after_the_window_and_its_late_copy_is_skipped()
    {
        // Client side: a follower forwards x, gives up on it, and after the retry window its
        // later forwards carry a floor past x.
        await using var kit = new NodeTestKit();
        var follower = await kit.StartAsync(A, ThreeVoters, configure: b => b.WithTiming(RaftTimingOptions.Default with { ProposalRetryWindow = Window }));
        var peer = await kit.StartPeerAsync(B);
        await peer.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
        await NodeTestKit.EventuallyAsync(() => follower.LeaderId == B, "the heartbeat makes A follow the peer");

        using var cancel = new CancellationTokenSource();
        var x = follower.ProposeAsync("x"u8.ToArray(), cancel.Token);
        await NodeTestKit.EventuallyAsync(() => peer.ReceivedBodies<ForwardProposal>().Count() == 1, "A forwards x");
        await cancel.CancelAsync();
        var xId = (await x.Awaiting(t => t).Should().ThrowAsync<ProposalOutcomeUnknownException>()).Which.ProposalId!.Value;

        kit.Time.Advance(Window - TimeSpan.FromMilliseconds(1));
        _ = follower.ProposeAsync("y"u8.ToArray(), TestContext.Current.CancellationToken);
        await NodeTestKit.EventuallyAsync(() => peer.ReceivedBodies<ForwardProposal>().Count() == 2, "A forwards y");
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        _ = follower.ProposeAsync("z"u8.ToArray(), TestContext.Current.CancellationToken);
        await NodeTestKit.EventuallyAsync(() => peer.ReceivedBodies<ForwardProposal>().Count() == 3, "A forwards z");
        var late = follower.ProposeAsync("x"u8.ToArray(), xId, TestContext.Current.CancellationToken);

        var forwards = peer.ReceivedBodies<ForwardProposal>().ToList();
        forwards.Select(f => f.AckedUpTo).Should().Equal([0, 0, 1], "x settles once the window passed, and y still waits");
        (await late.Awaiting(t => t).Should().ThrowAsync<ProposalOutcomeUnknownException>()).Which.ProposalId
            .Should().BeNull("x is settled and cannot be retried");

        // Replicated side: a leader that gets z before the delayed copy of x skips x.
        await using var cluster = new NodeTestKit();
        var state = new CountingStateMachine();
        await StartSingleAsync(cluster, state, new GatedStorage());
        var sender = await cluster.StartPeerAsync(B);
        await sender.SendAsync(A, 0, forwards[2], OneVoterIncarnation);
        await sender.SendAsync(A, 0, forwards[0], OneVoterIncarnation);
        await cluster.RunUntilAsync(() => sender.ReceivedBodies<ForwardProposalResult>().Count() == 2, Limit, "the leader answers both");

        state.Applied.Should().Equal(["z"], "x is at or below the floor z carried");
        sender.ReceivedBodies<ForwardProposalResult>().Single(r => r.ProposalId == xId).Status
            .Should().Be(ForwardProposalStatus.Rejected, "x's outcome stays unknown");
    }

    [Fact]
    public async Task Retry_while_the_first_forward_waits_shares_its_answer()
    {
        await using var kit = new NodeTestKit();
        var follower = await kit.StartAsync(A, ThreeVoters);
        var peer = await kit.StartPeerAsync(B);
        await peer.SendAsync(A, 1, new AppendEntries(0, 0, [], 0), ThreeVotersIncarnation);
        await NodeTestKit.EventuallyAsync(() => follower.LeaderId == B, "the heartbeat makes A follow the peer");

        using var cancel = new CancellationTokenSource();
        var first = follower.ProposeAsync("x"u8.ToArray(), cancel.Token);
        await NodeTestKit.EventuallyAsync(() => peer.ReceivedBodies<ForwardProposal>().Count() == 1, "A forwards x");
        await cancel.CancelAsync();
        var id = (await first.Awaiting(t => t).Should().ThrowAsync<ProposalOutcomeUnknownException>()).Which.ProposalId!.Value;
        var retry = follower.ProposeAsync("x"u8.ToArray(), id, TestContext.Current.CancellationToken);
        await kit.SettleAsync();
        await peer.SendAsync(A, 1, new ForwardProposalResult(id, ForwardProposalStatus.Applied, "x#1"u8.ToArray(), null), ThreeVotersIncarnation);

        Encoding.UTF8.GetString((await retry.WaitAsync(Limit, TestContext.Current.CancellationToken)).Span).Should().Be("x#1");
        peer.ReceivedBodies<ForwardProposal>().Should().ContainSingle("the forward in flight carries the retry");
    }

    [Fact]
    public void Retry_window_must_be_shorter_than_the_session_timeout()
    {
        var timing = RaftTimingOptions.Default with { ProposalRetryWindow = RaftTimingOptions.Default.ClientSessionTimeout };

        var act = () => new RaftNodeBuilder(NodeTestKit.Cluster).WithTiming(timing);

        act.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be(nameof(RaftTimingOptions.ProposalRetryWindow));
    }

    private static async Task<RaftNode> StartSingleAsync(NodeTestKit kit, IStateMachine state, IRaftStorage storage)
    {
        var node = await kit.StartAsync(A, OneVoter, storage, stateMachine: state);
        await kit.RunUntilAsync(() => node.IsLeader && node.CommitIndex == 1, Limit, "the single voter elects itself and commits its no-op");
        return node;
    }
}
