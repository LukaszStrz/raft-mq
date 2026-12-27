using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using RaftMq.Messages;
using RaftMq.Serialization;

namespace RaftMq.Tests.Serialization;

public sealed class InboundEnvelopeFilterTests
{
    private static readonly NodeId Self = NodeId.New();
    private static readonly NodeId Other = NodeId.New();
    private static readonly NodeId Third = NodeId.New();

    private readonly ListLogger logger = new();
    private readonly FakeTimeProvider time = new();
    private readonly InboundEnvelopeFilter filter;

    public InboundEnvelopeFilterTests()
    {
        filter = new InboundEnvelopeFilter("orders", ProtocolVersion.Current, JsonMessageSerializer.Default, logger, time);
    }

    [Fact]
    public void Accepts_a_message_of_the_same_version_and_cluster()
    {
        filter.TryAccept(Payload(Other), out var envelope).Should().BeTrue();

        envelope!.From.Should().Be(Other);
        envelope.Body.Should().Be(new RequestVoteResult(true, false));
        logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    [InlineData(0, 9)]
    public void Drops_another_protocol_version_and_warns_once_per_sender(int major, int minor)
    {
        var version = new ProtocolVersion(major, minor);

        filter.TryAccept(Payload(Other, version: version), out var envelope).Should().BeFalse();
        envelope.Should().BeNull();
        filter.TryAccept(Payload(Other, version: version), out _).Should().BeFalse();
        filter.TryAccept(Payload(Third, version: version), out _).Should().BeFalse();

        logger.Entries.Select(e => (e.Level, e.EventId)).Should().Equal(
            (LogLevel.Warning, 1001), (LogLevel.Debug, 1001), (LogLevel.Warning, 1001));
        logger.Entries[0].Message.Should().Contain(Other.ToString()).And.Contain(version.ToString()).And.Contain("1.0");
        logger.Entries[2].Message.Should().Contain(Third.ToString());
    }

    [Fact]
    public void Checks_the_version_before_reading_the_body()
    {
        var json = $$$"""{"v":"2.0","cluster":"orders","from":"{{{Other}}}","type":"SomethingNew","body":[]}""";

        filter.TryAccept(Encoding.UTF8.GetBytes(json), out _).Should().BeFalse();

        logger.Entries.Should().ContainSingle().Which.EventId.Should().Be(1001);
    }

    [Fact]
    public void Logs_a_foreign_cluster_name_cut_and_without_control_characters()
    {
        filter.TryAccept(Payload(Other, cluster: "evil\r\n\u001b[31mforged\u2028line" + new string('x', 10_000)), out _).Should().BeFalse();

        var message = logger.Entries.Should().ContainSingle().Which.Message;
        message.Should().Contain("evil???[31mforged?line").And.Contain("…");
        message.Any(char.IsControl).Should().BeFalse();
        message.Length.Should().BeLessThan(500);
    }

    [Fact]
    public void Logs_a_malformed_body_without_the_senders_text()
    {
        // System.Text.Json names the path of a value it can't read, and a metadata key is part of it.
        var key = "evil\\r\\n\\u001b[31mforged line" + new string('x', 10_000);
        var json = $$$"""{"v":"1.0","cluster":"orders","from":"{{{Other}}}","type":"Announce","term":1,"incarnation":"","body":{"libraryVersion":"1.0","startedAt":"2026-01-01T00:00:00+00:00","metadata":{"{{{key}}}":5},"proposedSet":[]}}""";

        filter.TryAccept(Encoding.UTF8.GetBytes(json), out _).Should().BeFalse();

        var entry = logger.Entries.Should().ContainSingle().Which;
        entry.EventId.Should().Be(1003);
        (entry.Message + entry.Exception).Length.Should().BeLessThan(1_000);
        (entry.Message + entry.Exception).Should().NotContain("\u001b");
    }

    [Fact]
    public void Drops_a_foreign_cluster_and_warns_once_per_sender()
    {
        filter.TryAccept(Payload(Other, cluster: "payments"), out _).Should().BeFalse();
        filter.TryAccept(Payload(Other, cluster: "payments"), out _).Should().BeFalse();
        filter.TryAccept(Payload(Third, cluster: "Orders"), out _).Should().BeFalse();

        logger.Entries.Select(e => (e.Level, e.EventId)).Should().Equal(
            (LogLevel.Warning, 1002), (LogLevel.Debug, 1002), (LogLevel.Warning, 1002));
        logger.Entries[0].Message.Should().Contain(Other.ToString()).And.Contain("'payments'").And.Contain("'orders'");
    }

    [Fact]
    public void Each_kind_of_drop_warns_separately_for_the_same_sender()
    {
        filter.TryAccept(Payload(Other, version: new ProtocolVersion(2, 0)), out _).Should().BeFalse();
        filter.TryAccept(Payload(Other, cluster: "payments"), out _).Should().BeFalse();

        logger.Entries.Should().OnlyContain(e => e.Level == LogLevel.Warning).And.HaveCount(2);
    }

    [Fact]
    public void Drops_a_malformed_body_and_warns_once_per_sender()
    {
        var json = $$$"""{"v":"1.0","cluster":"orders","from":"{{{Other}}}","type":"RequestVoteResult","term":1,"incarnation":"","body":{}}""";

        filter.TryAccept(Encoding.UTF8.GetBytes(json), out _).Should().BeFalse();
        filter.TryAccept(Encoding.UTF8.GetBytes(json), out _).Should().BeFalse();

        logger.Entries.Select(e => (e.Level, e.EventId)).Should().Equal((LogLevel.Warning, 1003), (LogLevel.Debug, 1003));
        logger.Entries[0].Message.Should().Contain(Other.ToString());
        logger.Entries[0].Exception.Should().BeOfType<FormatException>();
    }

    [Fact]
    public void Drops_an_unreadable_payload_and_warns_once()
    {
        filter.TryAccept("garbage"u8.ToArray(), out _).Should().BeFalse();
        filter.TryAccept(ReadOnlyMemory<byte>.Empty, out _).Should().BeFalse();

        logger.Entries.Select(e => (e.Level, e.EventId)).Should().Equal((LogLevel.Warning, 1004), (LogLevel.Debug, 1004));
    }

    [Fact]
    public void Warns_again_after_forgetting_once_too_many_senders_were_seen()
    {
        var version = new ProtocolVersion(9, 9);
        filter.TryAccept(Payload(Other, version: version), out _);
        for (var i = 1; i < InboundEnvelopeFilter.MaxRememberedSenders; i++)
        {
            // A new minute each time, so that the global limit lets every sender's warning out.
            time.Advance(TimeSpan.FromMinutes(1));
            filter.TryAccept(Payload(NodeId.New(), version: version), out _);
        }

        filter.TryAccept(Payload(Other, version: version), out _);
        logger.Entries[^1].Level.Should().Be(LogLevel.Debug);

        // Past the global warning limit's window, so that only the per-sender memory decides.
        time.Advance(TimeSpan.FromMinutes(1));
        filter.TryAccept(Payload(NodeId.New(), version: version), out _);
        filter.TryAccept(Payload(Other, version: version), out _);

        logger.Entries[^1].Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public void Writes_at_most_a_few_warnings_a_minute_across_all_senders()
    {
        var version = new ProtocolVersion(9, 9);
        for (var i = 0; i < InboundEnvelopeFilter.MaxWarningsPerMinute + 5; i++)
        {
            filter.TryAccept(Payload(NodeId.New(), version: version), out _);
        }

        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(InboundEnvelopeFilter.MaxWarningsPerMinute);
        logger.Entries.Skip(InboundEnvelopeFilter.MaxWarningsPerMinute).Should().AllSatisfy(e => e.Level.Should().Be(LogLevel.Debug));

        time.Advance(TimeSpan.FromMinutes(1));
        filter.TryAccept(Payload(NodeId.New(), version: version), out _);

        logger.Entries[^1].Level.Should().Be(LogLevel.Warning, "a new minute allows warnings again");
    }

    [Fact]
    public void A_sender_held_back_by_the_global_limit_warns_on_its_next_drop_after_the_window()
    {
        var version = new ProtocolVersion(9, 9);
        for (var i = 0; i < InboundEnvelopeFilter.MaxWarningsPerMinute; i++)
        {
            filter.TryAccept(Payload(NodeId.New(), version: version), out _);
        }

        filter.TryAccept(Payload(Other, version: version), out _);
        logger.Entries[^1].Level.Should().Be(LogLevel.Debug, "the limit is spent");

        time.Advance(TimeSpan.FromMinutes(1));
        filter.TryAccept(Payload(Other, version: version), out _);

        logger.Entries[^1].Level.Should().Be(LogLevel.Warning, "the held-back warning is not lost");
        filter.TryAccept(Payload(Other, version: version), out _);
        logger.Entries[^1].Level.Should().Be(LogLevel.Debug, "each sender warns once");
    }

    [Fact]
    public void Says_why_it_dropped_a_message()
    {
        filter.TryAccept(Payload(Other, version: new ProtocolVersion(9, 9)), out _, out var version).Should().BeFalse();
        filter.TryAccept(Payload(Other, cluster: "billing"), out _, out var cluster).Should().BeFalse();
        filter.TryAccept("garbage"u8.ToArray(), out _, out var unreadable).Should().BeFalse();

        version.Should().Be(InboundEnvelopeFilter.DropReason.VersionMismatch);
        cluster.Should().Be(InboundEnvelopeFilter.DropReason.ForeignCluster);
        unreadable.Should().Be(InboundEnvelopeFilter.DropReason.Malformed);
    }

    [Fact]
    public void Is_safe_to_call_from_many_threads()
    {
        var version = new ProtocolVersion(2, 0);

        Parallel.For(0, 1000, _ => filter.TryAccept(Payload(Other, version: version), out var _));

        logger.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle();
    }

    [Fact]
    public void Validates_its_arguments()
    {
        ((Action)(() => _ = new InboundEnvelopeFilter("", ProtocolVersion.Current, JsonMessageSerializer.Default, logger)))
            .Should().Throw<ArgumentException>();
        ((Action)(() => _ = new InboundEnvelopeFilter("c", ProtocolVersion.Current, null!, logger)))
            .Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new InboundEnvelopeFilter("c", ProtocolVersion.Current, JsonMessageSerializer.Default, null!)))
            .Should().Throw<ArgumentNullException>();
    }

    private static byte[] Payload(NodeId from, string cluster = "orders", ProtocolVersion? version = null) =>
        JsonMessageSerializer.Default.Serialize(new Envelope(
            version ?? ProtocolVersion.Current, cluster, from, Self, 1, string.Empty, new RequestVoteResult(true, false)));

    private sealed class ListLogger : ILogger
    {
        private readonly Lock gate = new();
        private readonly List<LogEntry> entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (gate)
                {
                    return [.. entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (gate)
            {
                entries.Add(new LogEntry(logLevel, eventId.Id, formatter(state, exception), exception));
            }
        }
    }

    private sealed record LogEntry(LogLevel Level, int EventId, string Message, Exception? Exception);
}
