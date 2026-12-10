using System.Text;

namespace RaftMq.Engine;

/// <summary>
/// Replicated client sessions: the state that makes every command apply at most once although the
/// transport may duplicate or reorder a forwarded proposal and a caller may retry it.
/// </summary>
/// <remarks>
/// <para>
/// Every node runs the same entries through <see cref="Admit"/> in log order and records the
/// outcome of each command it applies with <see cref="Record"/>, so every node holds the same
/// sessions after the same entry and takes the same decisions. Per client, a session keeps the
/// floor (the highest <c>ackedUpTo</c> seen; it only goes up, because a reordered proposal may
/// carry an older one) and the outcomes of the applied sequences above it.
/// </para>
/// <para>
/// Time is the log's: <see cref="ClusterTime"/> is the highest leader stamp applied so far, and a
/// session expires once it has been idle for longer than the session timeout of that time. Stamps
/// never go backwards along the log, so expiry happens at the same entry on every node, whatever
/// its own clock says. A leader whose clock runs far ahead moves the cluster time on for good and
/// expires sessions early (alike on every node); exactly-once apply assumes leader clocks are
/// never ahead by more than the session timeout less the retry window (spec, Exactly-once apply).
/// </para>
/// </remarks>
internal sealed class ClientSessions
{
    private const byte SnapshotVersion = 1;

    private readonly TimeSpan _timeout;
    private readonly Dictionary<Guid, Session> _sessions = [];
    private DateTimeOffset _nextExpiry = DateTimeOffset.MaxValue;

    /// <summary>
    /// Creates an empty session table.
    /// </summary>
    /// <param name="timeout">How long a session may stay idle, in cluster time, before it expires.</param>
    public ClientSessions(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _timeout = timeout;
    }

    /// <summary>
    /// Gets the highest leader stamp of the entries admitted so far.
    /// </summary>
    public DateTimeOffset ClusterTime { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>
    /// Gets how many sessions are open.
    /// </summary>
    public int Count => _sessions.Count;

    /// <summary>
    /// Gets the clients whose sessions the last <see cref="Admit"/> expired, in client id order.
    /// </summary>
    public IReadOnlyList<Guid> LastExpired { get; private set; } = [];

    /// <summary>
    /// Gets the floor of <paramref name="clientId"/>'s session, or <see langword="null"/> without one.
    /// </summary>
    public long? FloorOf(Guid clientId) => _sessions.TryGetValue(clientId, out var session) ? session.Floor : null;

    /// <summary>
    /// Gets how many outcomes <paramref name="clientId"/>'s session holds.
    /// </summary>
    public int CachedCountOf(Guid clientId) => _sessions.TryGetValue(clientId, out var session) ? session.Outcomes.Count : 0;

    /// <summary>
    /// Takes the next committed entry, in log order: moves the cluster time to its stamp, expires
    /// idle sessions, and decides whether the state machine applies it.
    /// </summary>
    public Admission Admit(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Advance(entry.Timestamp);
        if (entry.Kind != LogEntryKind.Command)
        {
            return new Admission(AdmissionVerdict.NotCommand, null, default, default);
        }

        if (!ProposalHeader.TryRead(entry.Payload, out var header, out var command))
        {
            // Only the engine writes command entries, always with a header.
            throw new InvalidDataException($"Command entry {entry.Index} has no valid session header.");
        }

        var id = header.Id;
        if (!_sessions.TryGetValue(id.ClientId, out var session))
        {
            session = new Session();
            _sessions.Add(id.ClientId, session);
            if (_nextExpiry == DateTimeOffset.MaxValue)
            {
                _nextExpiry = ClusterTime + _timeout;
            }
        }

        session.LastActive = ClusterTime;
        if (header.AckedUpTo > session.Floor)
        {
            session.Floor = header.AckedUpTo;
            while (session.Outcomes.Count > 0 && session.Outcomes.Keys.First() <= session.Floor)
            {
                session.Outcomes.Remove(session.Outcomes.Keys.First());
            }
        }

        if (session.Outcomes.TryGetValue(id.Sequence, out var outcome))
        {
            return new Admission(AdmissionVerdict.Duplicate, id, command, outcome);
        }

        return id.Sequence <= session.Floor
            ? new Admission(AdmissionVerdict.BelowFloor, id, command, default)
            : new Admission(AdmissionVerdict.Apply, id, command, default);
    }

    /// <summary>
    /// Records the outcome of a command that <see cref="Admit"/> let apply.
    /// </summary>
    public void Record(ProposalId id, CachedOutcome outcome)
    {
        if (_sessions.TryGetValue(id.ClientId, out var session) && id.Sequence > session.Floor)
        {
            session.Outcomes[id.Sequence] = outcome;
        }
    }

    /// <summary>
    /// Writes the sessions and the cluster time, in a stable order, for a snapshot.
    /// </summary>
    public void WriteTo(Stream destination)
    {
        using var writer = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true);
        writer.Write(SnapshotVersion);
        writer.Write(ClusterTime.UtcTicks);
        writer.Write(_sessions.Count);
        foreach (var (clientId, session) in _sessions.OrderBy(s => s.Key))
        {
            writer.Write(clientId.ToByteArray());
            writer.Write(session.Floor);
            writer.Write(session.LastActive.UtcTicks);
            writer.Write(session.Outcomes.Count);
            foreach (var (sequence, outcome) in session.Outcomes)
            {
                writer.Write(sequence);
                writer.Write(outcome.Failed);
                writer.Write(outcome.Data.Length);
                writer.Write(outcome.Data.Span);
            }
        }
    }

    /// <summary>
    /// Reads sessions that <see cref="WriteTo"/> wrote.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is not a session table.</exception>
    public static ClientSessions ReadFrom(Stream source, TimeSpan timeout)
    {
        var sessions = new ClientSessions(timeout);
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        try
        {
            if (reader.ReadByte() != SnapshotVersion)
            {
                throw new InvalidDataException("Unknown client session format.");
            }

            sessions.ClusterTime = new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero);
            var count = ReadCount(reader);
            for (var i = 0; i < count; i++)
            {
                var clientId = new Guid(ReadExactly(reader, 16));
                var session = new Session
                {
                    Floor = reader.ReadInt64(),
                    LastActive = new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero),
                };
                var outcomes = ReadCount(reader);
                for (var j = 0; j < outcomes; j++)
                {
                    var sequence = reader.ReadInt64();
                    var failed = reader.ReadBoolean();
                    var data = ReadExactly(reader, ReadCount(reader));
                    session.Outcomes.Add(sequence, new CachedOutcome(failed, data));
                }

                sessions._sessions.Add(clientId, session);
                var expiry = session.LastActive + timeout;
                sessions._nextExpiry = expiry < sessions._nextExpiry ? expiry : sessions._nextExpiry;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("The client session data is damaged.", ex);
        }

        return sessions;
    }

    private static int ReadCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        var stream = reader.BaseStream;
        return count >= 0 && (!stream.CanSeek || count <= stream.Length - stream.Position)
            ? count
            : throw new InvalidDataException("The client session data is damaged.");
    }

    private static byte[] ReadExactly(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(count);
        return bytes.Length == count ? bytes : throw new EndOfStreamException();
    }

    private void Advance(DateTimeOffset stamp)
    {
        LastExpired = [];
        if (stamp > ClusterTime)
        {
            ClusterTime = stamp;
        }

        if (ClusterTime <= _nextExpiry)
        {
            return;
        }

        var expired = _sessions.Where(s => ClusterTime - s.Value.LastActive > _timeout).Select(s => s.Key).Order().ToList();
        foreach (var clientId in expired)
        {
            _sessions.Remove(clientId);
        }

        LastExpired = expired;
        _nextExpiry = _sessions.Count == 0
            ? DateTimeOffset.MaxValue
            : _sessions.Values.Min(s => s.LastActive) + _timeout;
    }

    private sealed class Session
    {
        public long Floor { get; set; }

        public DateTimeOffset LastActive { get; set; }

        public SortedDictionary<long, CachedOutcome> Outcomes { get; } = [];
    }
}

/// <summary>
/// What replicated client sessions decided about an entry.
/// </summary>
internal enum AdmissionVerdict
{
    /// <summary>Not a command: nothing to apply.</summary>
    NotCommand,

    /// <summary>A new command: the state machine applies it.</summary>
    Apply,

    /// <summary>A command already applied: skip it and answer with its cached outcome.</summary>
    Duplicate,

    /// <summary>A command at or below its client's floor: skip it; its outcome is unknown.</summary>
    BelowFloor,
}

/// <summary>
/// The decision about one entry.
/// </summary>
/// <param name="Verdict">What to do with the entry.</param>
/// <param name="Id">The command's proposal id, or <see langword="null"/> for an entry that is not a command.</param>
/// <param name="Command">The application's command, without the session header.</param>
/// <param name="Cached">For a duplicate, the outcome of its first apply.</param>
internal readonly record struct Admission(AdmissionVerdict Verdict, ProposalId? Id, ReadOnlyMemory<byte> Command, CachedOutcome Cached);

/// <summary>
/// The outcome of an applied command as a session keeps it: the state machine's result, or, if it
/// threw, the UTF-8 text of the exception's type name, a line feed and its message.
/// </summary>
internal readonly record struct CachedOutcome(bool Failed, ReadOnlyMemory<byte> Data);
