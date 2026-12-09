using System.Collections.Immutable;
using RaftMq.Messages;

namespace RaftMq.Tests.Messages;

public sealed class AppendEntriesTests
{
    [Fact]
    public void A_default_entries_array_is_stored_as_empty()
    {
        var heartbeat = new AppendEntries(0, 0, default, 0);

        heartbeat.Entries.IsDefault.Should().BeFalse();
        heartbeat.Entries.Should().BeEmpty();
    }

    [Fact]
    public void A_default_entries_array_set_through_with_is_stored_as_empty()
    {
        var entry = new LogEntry(1, 1, LogEntryKind.NoOp, DateTimeOffset.UnixEpoch, ReadOnlyMemory<byte>.Empty);
        var request = new AppendEntries(0, 0, [entry], 0);

        var copy = request with { Entries = default };

        request.Entries.Should().ContainSingle();
        copy.Entries.IsDefault.Should().BeFalse();
        copy.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Keeps_the_entries_it_was_given()
    {
        var entry = new LogEntry(3, 2, LogEntryKind.NoOp, DateTimeOffset.UnixEpoch, ReadOnlyMemory<byte>.Empty);

        new AppendEntries(2, 2, ImmutableArray.Create(entry), 2).Entries.Should().Equal(entry);
    }
}
