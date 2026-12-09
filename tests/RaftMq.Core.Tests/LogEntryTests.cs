namespace RaftMq.Tests;

public sealed class LogEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Holds_its_fields()
    {
        byte[] payload = [1, 2, 3];

        var entry = new LogEntry(5, 2, LogEntryKind.Command, Now, payload);

        entry.Index.Should().Be(5);
        entry.Term.Should().Be(2);
        entry.Kind.Should().Be(LogEntryKind.Command);
        entry.Timestamp.Should().Be(Now);
        entry.Payload.ToArray().Should().Equal(payload);
        entry.ToString().Should().Be("Command #5 (term 2, 3 bytes)");
    }

    [Theory]
    [InlineData(LogEntryKind.Command)]
    [InlineData(LogEntryKind.Configuration)]
    [InlineData(LogEntryKind.NoOp)]
    [InlineData(LogEntryKind.Session)]
    [InlineData(LogEntryKind.Dissolve)]
    public void Accepts_every_kind(LogEntryKind kind)
    {
        new LogEntry(1, 1, kind, Now, ReadOnlyMemory<byte>.Empty).Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    public void Rejects_index_or_term_below_one(long index, long term)
    {
        var create = () => new LogEntry(index, term, LogEntryKind.NoOp, Now, ReadOnlyMemory<byte>.Empty);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Rejects_an_undefined_kind()
    {
        var create = () => new LogEntry(1, 1, (LogEntryKind)99, Now, ReadOnlyMemory<byte>.Empty);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }
}
