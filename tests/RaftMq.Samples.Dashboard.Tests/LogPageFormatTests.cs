using RaftMq.Samples.Dashboard.Monitoring;

namespace RaftMq.Samples.Dashboard.Tests;

public sealed class LogPageFormatTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Describes_each_kind_of_entry()
    {
        static string Name(string id) => id == "aa" ? "n1" : id;

        LogPageFormat.Describe(Entry("Command") with { Operation = "set", Key = "k", Value = "v", ValueBytes = 1 }, Name).Should().Be("set k = v");
        LogPageFormat.Describe(Entry("Command") with { Operation = "set", Key = "k", Value = "vvv", ValueBytes = 9000, Truncated = true }, Name)
            .Should().Be("set k = vvv … (9000 bytes)");
        LogPageFormat.Describe(Entry("Command") with { Operation = "delete", Key = "k" }, Name).Should().Be("delete k");
        LogPageFormat.Describe(Entry("Command") with { Operation = "unknown" }, Name).Should().Be("command (7 bytes)");
        LogPageFormat.Describe(Entry("Configuration") with { Voters = ["aa", "bb"], Learners = ["cc"], Tombstones = 2 }, Name)
            .Should().Be("voters n1, bb · learners cc · 2 removed");
        LogPageFormat.Describe(Entry("NoOp"), Name).Should().StartWith("no-op");
        LogPageFormat.Describe(Entry("Session"), Name).Should().Be("client session housekeeping");
    }

    [Fact]
    public void State_follows_the_node_commit_and_applied_indexes()
    {
        var page = Page(snapshot: 0, last: 3, commit: 2, applied: 1, 1, 2, 3);

        page.Entries.Select(e => LogPageFormat.State(page, e))
            .Should().Equal(LogEntryState.Applied, LogEntryState.Committed, LogEntryState.Uncommitted);
    }

    [Fact]
    public void Older_pages_stop_at_the_snapshot()
    {
        LogPageFormat.OlderFrom(Page(snapshot: 0, last: 100, commit: 100, applied: 100, 91, 100), limit: 10).Should().Be(81);
        LogPageFormat.OlderFrom(Page(snapshot: 0, last: 100, commit: 100, applied: 100, 5, 14), limit: 10).Should().Be(1);
        LogPageFormat.OlderFrom(Page(snapshot: 0, last: 100, commit: 100, applied: 100, 1, 10), limit: 10).Should().BeNull();
        LogPageFormat.OlderFrom(Page(snapshot: 40, last: 100, commit: 100, applied: 100, 45, 54), limit: 10).Should().Be(41);
        LogPageFormat.OlderFrom(Page(snapshot: 40, last: 100, commit: 100, applied: 100, 41, 50), limit: 10).Should().BeNull();
    }

    [Fact]
    public void Newer_pages_end_by_following_the_newest_entries()
    {
        LogPageFormat.NewerFrom(Page(snapshot: 0, last: 100, commit: 100, applied: 100, 41, 50), limit: 10).Should().Be(51);
        LogPageFormat.NewerFrom(Page(snapshot: 0, last: 100, commit: 100, applied: 100, 81, 90), limit: 10).Should().BeNull();
    }

    private static LogEntryReport Entry(string kind, long index = 1) => new(index, 1, kind, At, PayloadBytes: 7);

    private static NodeLogReport Page(long snapshot, long last, long commit, long applied, long first, long end) =>
        new("aa", snapshot, snapshot == 0 ? 0 : 1, last, commit, applied, [.. LongRange(first, end).Select(i => Entry("Command", i))]);

    private static NodeLogReport Page(long snapshot, long last, long commit, long applied, params long[] indexes) =>
        new("aa", snapshot, 0, last, commit, applied, [.. indexes.Select(i => Entry("Command", i))]);

    private static IEnumerable<long> LongRange(long first, long last)
    {
        for (var i = first; i <= last; i++)
        {
            yield return i;
        }
    }
}
