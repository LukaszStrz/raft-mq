using System.Text;
using RaftMq.Engine;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Replicated client sessions (T15): the skip rules, the floor, expiry by cluster time and the
/// snapshot form.
/// </summary>
public sealed class ClientSessionsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
    private static readonly Guid Alice = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Bob = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    [Fact]
    public void Duplicate_is_skipped_with_the_cached_outcome_of_the_first_apply()
    {
        var sessions = new ClientSessions(Timeout);

        var first = sessions.Admit(Command(1, Alice, 1, 0, "set"));
        sessions.Record(first.Id!.Value, new CachedOutcome(false, "result"u8.ToArray()));
        var second = sessions.Admit(Command(2, Alice, 1, 0, "set"));

        first.Verdict.Should().Be(AdmissionVerdict.Apply);
        Encoding.UTF8.GetString(first.Command.Span).Should().Be("set", "the state machine gets the command without the header");
        second.Verdict.Should().Be(AdmissionVerdict.Duplicate);
        second.Cached.Failed.Should().BeFalse();
        second.Cached.Data.ToArray().Should().Equal("result"u8.ToArray());
    }

    [Fact]
    public void Duplicate_of_a_failed_apply_gets_the_failure()
    {
        var sessions = new ClientSessions(Timeout);
        var first = sessions.Admit(Command(1, Alice, 1, 0));
        sessions.Record(first.Id!.Value, new CachedOutcome(true, ApplyFailure.Describe(new FormatException("bad"))));

        var second = sessions.Admit(Command(2, Alice, 1, 0));

        second.Verdict.Should().Be(AdmissionVerdict.Duplicate);
        var failure = ApplyFailure.ToException(second.Cached.Data);
        (failure.ExceptionType, failure.Message).Should().Be((typeof(FormatException).FullName, "bad"));
    }

    [Fact]
    public void Reordered_proposals_all_apply_once()
    {
        var sessions = new ClientSessions(Timeout);
        var verdicts = new List<AdmissionVerdict>();
        var index = 0L;
        foreach (var sequence in new long[] { 3, 1, 2, 1, 3, 2 })
        {
            var admission = sessions.Admit(Command(++index, Alice, sequence, 0));
            if (admission.Verdict == AdmissionVerdict.Apply)
            {
                sessions.Record(admission.Id!.Value, default);
            }

            verdicts.Add(admission.Verdict);
        }

        verdicts.Should().Equal(
            AdmissionVerdict.Apply,
            AdmissionVerdict.Apply,
            AdmissionVerdict.Apply,
            AdmissionVerdict.Duplicate,
            AdmissionVerdict.Duplicate,
            AdmissionVerdict.Duplicate);
    }

    [Fact]
    public void Floor_only_rises_and_drops_the_outcomes_at_or_below_it()
    {
        var sessions = new ClientSessions(Timeout);
        Apply(sessions, Command(1, Alice, 1, 0));
        Apply(sessions, Command(2, Alice, 2, 0));
        Apply(sessions, Command(3, Alice, 3, 0));
        sessions.CachedCountOf(Alice).Should().Be(3);

        Apply(sessions, Command(4, Alice, 5, ackedUpTo: 2));
        sessions.FloorOf(Alice).Should().Be(2);
        sessions.CachedCountOf(Alice).Should().Be(2, "the outcomes of 1 and 2 are dropped");

        var reordered = sessions.Admit(Command(5, Alice, 4, ackedUpTo: 1));
        sessions.FloorOf(Alice).Should().Be(2, "an older, lower floor from a reordered proposal is ignored");
        reordered.Verdict.Should().Be(AdmissionVerdict.Apply, "4 is above the floor and new");

        sessions.Admit(Command(6, Alice, 2, ackedUpTo: 1)).Verdict.Should().Be(AdmissionVerdict.BelowFloor);
        sessions.Admit(Command(7, Alice, 3, ackedUpTo: 1)).Verdict.Should().Be(AdmissionVerdict.Duplicate, "3 is above the floor and applied");
    }

    [Fact]
    public void Proposal_at_or_below_its_own_floor_is_skipped()
    {
        var sessions = new ClientSessions(Timeout);

        sessions.Admit(Command(1, Alice, 4, ackedUpTo: 4)).Verdict.Should().Be(AdmissionVerdict.BelowFloor);
        sessions.Admit(Command(2, Bob, 4, ackedUpTo: 3)).Verdict.Should().Be(AdmissionVerdict.Apply);
    }

    [Fact]
    public void Clients_have_separate_sessions()
    {
        var sessions = new ClientSessions(Timeout);
        Apply(sessions, Command(1, Alice, 1, 0));

        sessions.Admit(Command(2, Bob, 1, 0)).Verdict.Should().Be(AdmissionVerdict.Apply);
        sessions.Count.Should().Be(2);
    }

    [Fact]
    public void Session_expires_after_the_timeout_of_cluster_time_and_any_entry_moves_the_time()
    {
        var sessions = new ClientSessions(Timeout);
        Apply(sessions, Command(1, Alice, 1, 0, at: T0));
        Apply(sessions, Command(2, Bob, 1, 0, at: T0 + TimeSpan.FromMinutes(5)));

        sessions.Admit(NoOp(3, T0 + Timeout));
        sessions.LastExpired.Should().BeEmpty("Alice was idle for exactly the timeout, not longer");

        sessions.Admit(NoOp(4, T0 + Timeout + TimeSpan.FromTicks(1)));
        sessions.LastExpired.Should().Equal(Alice);
        sessions.FloorOf(Alice).Should().BeNull();
        sessions.FloorOf(Bob).Should().Be(0);

        // A duplicate after expiry finds no session, so it applies again: retries must come within
        // the retry window, which is shorter than the timeout.
        sessions.Admit(Command(5, Alice, 1, 0, at: T0 + Timeout + TimeSpan.FromTicks(1))).Verdict.Should().Be(AdmissionVerdict.Apply);
    }

    [Fact]
    public void Cluster_time_never_goes_back()
    {
        var sessions = new ClientSessions(Timeout);
        sessions.Admit(NoOp(1, T0 + TimeSpan.FromMinutes(1)));
        sessions.Admit(NoOp(2, T0));

        sessions.ClusterTime.Should().Be(T0 + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void Every_node_expires_the_same_sessions_at_the_same_log_index()
    {
        // The same committed log, applied by a node that ran from the start and by one that
        // restarted from a snapshot halfway, with different local clocks: neither clock matters.
        var random = new Random(42);
        var clients = Enumerable.Range(1, 5).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
        var sequences = new long[clients.Length];
        var stamp = T0;
        var log = new List<LogEntry>();
        for (var index = 1L; index <= 400; index++)
        {
            stamp += TimeSpan.FromSeconds(random.Next(0, 90));
            if (random.NextDouble() < 0.2)
            {
                log.Add(NoOp(index, stamp));
                continue;
            }

            var client = random.Next(clients.Length);
            var sequence = random.NextDouble() < 0.2 && sequences[client] > 0 ? sequences[client] : ++sequences[client];
            log.Add(Command(index, clients[client], sequence, Math.Max(0, sequence - 2), at: stamp));
        }

        var expiredFromStart = Run(new ClientSessions(Timeout), log);

        var restarted = new ClientSessions(Timeout);
        var firstHalf = Run(restarted, log[..200]);
        using var snapshot = new MemoryStream();
        restarted.WriteTo(snapshot);
        snapshot.Position = 0;
        var secondHalf = Run(ClientSessions.ReadFrom(snapshot, Timeout), log[200..]);

        expiredFromStart.Should().Equal([.. firstHalf, .. secondHalf]);
        expiredFromStart.Should().Contain(e => e.Expired.Length > 0, "the log idles some clients for longer than the timeout");

        static List<(long Index, string Verdict, string Expired)> Run(ClientSessions sessions, List<LogEntry> entries)
        {
            var decisions = new List<(long, string, string)>();
            foreach (var entry in entries)
            {
                var admission = sessions.Admit(entry);
                if (admission.Verdict == AdmissionVerdict.Apply)
                {
                    sessions.Record(admission.Id!.Value, new CachedOutcome(false, BitConverter.GetBytes(entry.Index)));
                }

                decisions.Add((entry.Index, $"{admission.Verdict} {Convert.ToHexString(admission.Cached.Data.Span)}", string.Join(',', sessions.LastExpired)));
            }

            return decisions;
        }
    }

    [Fact]
    public void Snapshot_round_trips_the_sessions()
    {
        var sessions = new ClientSessions(Timeout);
        Apply(sessions, Command(1, Alice, 1, 0, at: T0));
        Apply(sessions, Command(2, Alice, 3, 0, at: T0 + TimeSpan.FromMinutes(1)));
        var failed = sessions.Admit(Command(3, Bob, 7, 5, at: T0 + TimeSpan.FromMinutes(2)));
        sessions.Record(failed.Id!.Value, new CachedOutcome(true, "System.FormatException\nbad"u8.ToArray()));

        using var stream = new MemoryStream();
        sessions.WriteTo(stream);
        stream.Position = 0;
        var restored = ClientSessions.ReadFrom(stream, Timeout);

        restored.ClusterTime.Should().Be(sessions.ClusterTime);
        restored.Count.Should().Be(2);
        (restored.FloorOf(Alice), restored.FloorOf(Bob)).Should().Be((0L, 5L));
        restored.Admit(Command(4, Alice, 3, 0)).Verdict.Should().Be(AdmissionVerdict.Duplicate);
        var duplicate = restored.Admit(Command(5, Bob, 7, 5));
        duplicate.Cached.Failed.Should().BeTrue();
        duplicate.Cached.Data.ToArray().Should().Equal("System.FormatException\nbad"u8.ToArray());
        restored.Admit(Command(6, Bob, 5, 5)).Verdict.Should().Be(AdmissionVerdict.BelowFloor);

        using var again = new MemoryStream();
        sessions.WriteTo(again);
        again.ToArray().Should().Equal(stream.ToArray(), "the form is stable");
    }

    [Fact]
    public void Damaged_snapshot_throws_InvalidDataException()
    {
        var sessions = new ClientSessions(Timeout);
        Apply(sessions, Command(1, Alice, 1, 0));
        using var stream = new MemoryStream();
        sessions.WriteTo(stream);

        var truncated = () => ClientSessions.ReadFrom(new MemoryStream(stream.ToArray()[..^4]), Timeout);
        var unknown = () => ClientSessions.ReadFrom(new MemoryStream([9]), Timeout);

        truncated.Should().Throw<InvalidDataException>();
        unknown.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Command_without_a_session_header_throws_InvalidDataException()
    {
        var sessions = new ClientSessions(Timeout);

        var admit = () => sessions.Admit(new LogEntry(1, 1, LogEntryKind.Command, T0, new byte[] { 1, 2 }));

        admit.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Header_round_trips_and_rejects_an_invalid_id()
    {
        var header = new ProposalHeader(new ProposalId(Alice, 7), 5);
        var payload = header.Prepend("cmd"u8);

        ProposalHeader.TryRead(payload, out var read, out var command).Should().BeTrue();
        read.Should().Be(header);
        command.ToArray().Should().Equal("cmd"u8.ToArray());
        ProposalHeader.TryRead(new byte[ProposalHeader.Size - 1], out _, out _).Should().BeFalse("too short");
        ProposalHeader.TryRead(new byte[ProposalHeader.Size], out _, out _).Should().BeFalse("an empty client id");
    }

    [Fact]
    public async Task Client_floor_passes_only_settled_proposals()
    {
        var client = new ProposalClient(Alice);
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();

        client.Next(first.Task).Should().Be(new ProposalHeader(new ProposalId(Alice, 1), 0));
        client.Next(second.Task).Should().Be(new ProposalHeader(new ProposalId(Alice, 2), 0));
        second.SetResult();
        client.AckedUpTo.Should().Be(0, "1 is not settled yet");
        first.SetException(new ProposalOutcomeUnknownException());
        await first.Task.ContinueWith(_ => { }, TestContext.Current.CancellationToken);
        client.AckedUpTo.Should().Be(2);
        client.Next(new TaskCompletionSource().Task).Should().Be(new ProposalHeader(new ProposalId(Alice, 3), 2));
    }

    private static void Apply(ClientSessions sessions, LogEntry entry)
    {
        var admission = sessions.Admit(entry);
        admission.Verdict.Should().Be(AdmissionVerdict.Apply);
        sessions.Record(admission.Id!.Value, new CachedOutcome(false, BitConverter.GetBytes(entry.Index)));
    }

    private static LogEntry Command(long index, Guid client, long sequence, long ackedUpTo, string command = "c", DateTimeOffset? at = null) =>
        new(index, 1, LogEntryKind.Command, at ?? T0, new ProposalHeader(new ProposalId(client, sequence), ackedUpTo).Prepend(Encoding.UTF8.GetBytes(command)));

    private static LogEntry NoOp(long index, DateTimeOffset at) => new(index, 1, LogEntryKind.NoOp, at, ReadOnlyMemory<byte>.Empty);
}
