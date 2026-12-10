using System.Collections.Immutable;
using RaftMq.Messages;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <summary>
/// The pure Raft core of one node: it takes an input and the current time, updates its state and
/// returns what to persist and send. It does no I/O, starts no timers and is not thread-safe; the
/// node loop owns it.
/// </summary>
/// <remarks>
/// <para>
/// This version implements leader election (Raft paper §5.2 and the election restriction of §5.4.1)
/// with PreVote and CheckQuorum (dissertation §9.6 and §6.2) over a static configuration. Log
/// replication and commit come later.
/// </para>
/// <para>
/// Following the dissertation (§4.2.1), a node answers RequestVote and AppendEntries without
/// checking that the sender is in its configuration. It counts only votes from voters in its own
/// configuration, and only a voter starts elections.
/// </para>
/// <para>
/// Terms come from the wire and may be as large as <see cref="long.MaxValue"/>. The node never
/// increments past that: at <see cref="long.MaxValue"/> it stops starting elections instead of
/// overflowing.
/// </para>
/// </remarks>
internal sealed partial class RaftStateMachine
{
    private readonly RaftTimingOptions _timing;
    private readonly Random _random;
    private readonly List<OutboundMessage> _outbox = [];
    private readonly HashSet<NodeId> _votesGranted = [];

    private long _lastLogIndex;
    private long _lastLogTerm;
    private DateTimeOffset _electionDeadline;
    private DateTimeOffset _heartbeatDue;
    private DateTimeOffset _leaderContact;
    private bool _persistPending;

    /// <summary>
    /// Creates the state machine from the node's stored state.
    /// </summary>
    /// <param name="self">This node's id.</param>
    /// <param name="configuration">The cluster configuration.</param>
    /// <param name="timing">The engine's timers.</param>
    /// <param name="random">The source of election timeout jitter; seed it for reproducible runs.</param>
    /// <param name="state">The state loaded from storage.</param>
    /// <param name="now">The current time, which starts the first election timeout.</param>
    /// <exception cref="ArgumentException"><paramref name="self"/> is the all-zero node id.</exception>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timing"/> is not valid, or <paramref name="state"/> holds a negative term or log position.</exception>
    public RaftStateMachine(
        NodeId self,
        ClusterConfiguration configuration,
        RaftTimingOptions timing,
        Random random,
        RaftStorageState state,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(timing);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(state);
        if (self == default)
        {
            throw new ArgumentException("The node id must be valid.", nameof(self));
        }

        timing.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(state.CurrentTerm, nameof(state));
        ArgumentOutOfRangeException.ThrowIfNegative(state.LastLogIndex, nameof(state));
        ArgumentOutOfRangeException.ThrowIfNegative(state.LastLogTerm, nameof(state));

        Self = self;
        Configuration = configuration;
        _timing = timing;
        _random = random;
        CurrentTerm = state.CurrentTerm;
        VotedFor = state.VotedFor;
        _lastLogIndex = state.LastLogIndex;
        _lastLogTerm = state.LastLogTerm;
        Role = FollowerRole;
        ResetElectionDeadline(now);
    }

    /// <summary>
    /// Gets this node's id.
    /// </summary>
    public NodeId Self { get; }

    /// <summary>
    /// Gets the cluster configuration.
    /// </summary>
    public ClusterConfiguration Configuration { get; }

    /// <summary>
    /// Gets the node's role.
    /// </summary>
    public RaftRole Role { get; private set; }

    /// <summary>
    /// Gets the current term.
    /// </summary>
    public long CurrentTerm { get; private set; }

    /// <summary>
    /// Gets the node this node voted for in <see cref="CurrentTerm"/>, or <see langword="null"/>.
    /// </summary>
    public NodeId? VotedFor { get; private set; }

    /// <summary>
    /// Gets the leader of <see cref="CurrentTerm"/> if known, otherwise <see langword="null"/>.
    /// </summary>
    public NodeId? Leader { get; private set; }

    /// <summary>
    /// Gets the node's role, term and known leader.
    /// </summary>
    public RaftStatus Status => new(Role, CurrentTerm, Leader);

    /// <summary>
    /// Gets when the node next needs a <see cref="Tick"/>: for a leader the next heartbeat or the
    /// moment it would lose its quorum, whichever comes first; otherwise the election deadline.
    /// </summary>
    public DateTimeOffset NextDeadline => Role == RaftRole.Leader
        ? Min(_heartbeatDue, QuorumDeadline())
        : _electionDeadline;

    private RaftRole FollowerRole => Configuration.IsLearner(Self) ? RaftRole.Learner : RaftRole.Follower;

    private int Quorum => (Configuration.Voters.Count / 2) + 1;

    /// <summary>
    /// Applies one input.
    /// </summary>
    /// <param name="input">What happened.</param>
    /// <param name="now">The current time.</param>
    /// <returns>What to persist and send, and the new status if it changed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is null.</exception>
    public StepResult Step(RaftInput input, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);

        var before = Status;
        switch (input)
        {
            case ReceivedMessage message:
                HandleMessage(message, now);
                break;
            case Tick:
                HandleTick(now);
                break;
        }

        return TakeResult(before);
    }

    private void HandleTick(DateTimeOffset now)
    {
        if (Role == RaftRole.Leader)
        {
            if (now >= QuorumDeadline())
            {
                StepDownForLostQuorum(now);
                return;
            }

            if (now >= _heartbeatDue)
            {
                SendHeartbeats(now);
            }

            return;
        }

        if (now >= _electionDeadline)
        {
            StartPreVote(now);
        }
    }

    private void HandleMessage(ReceivedMessage message, DateTimeOffset now)
    {
        if (message.From == Self)
        {
            return;
        }

        // A PreVote request carries the term the sender would use, not its current term, and so
        // does a granted PreVote answer. Neither may reach the higher-term rule below.
        if (message.Body is RequestVote { PreVote: true } preVote)
        {
            HandlePreVoteRequest(message.From, message.Term, preVote, now);
            return;
        }

        if (message.Body is RequestVoteResult { PreVote: true, VoteGranted: true })
        {
            HandlePreVoteGranted(message.From, message.Term, now);
            return;
        }

        // §5.1: a message with a higher term moves this node to that term as a follower. This
        // includes a rejected PreVote answer, which carries the voter's current term.
        if (message.Term > CurrentTerm)
        {
            BecomeFollower(message.Term, leader: null, now);
        }

        switch (message.Body)
        {
            case RequestVote request:
                HandleRequestVote(message.From, message.Term, request, now);
                break;
            case RequestVoteResult result:
                HandleRequestVoteResult(message.From, message.Term, result, now);
                break;
            case AppendEntries append:
                HandleAppendEntries(message.From, message.Term, append, now);
                break;
            case AppendEntriesResult:
                RecordFollowerContact(message.From, message.Term, now);
                break;
        }
    }

    private void HandleRequestVote(NodeId candidate, long term, RequestVote request, DateTimeOffset now)
    {
        // §5.1: reject a stale candidate and tell it the current term.
        if (term < CurrentTerm)
        {
            Send(candidate, new RequestVoteResult(VoteGranted: false, PreVote: false));
            return;
        }

        // §5.2: at most one vote per term (a repeated request from the same candidate gets the same
        // answer). §5.4.1: only for a candidate whose log is at least as up to date as ours.
        var granted = (VotedFor is null || VotedFor == candidate) && IsUpToDate(request.LastLogIndex, request.LastLogTerm);
        if (granted)
        {
            if (VotedFor is null)
            {
                VotedFor = candidate;
                _persistPending = true;
            }

            // A pre-candidate that votes for another candidate backs that election instead.
            if (Role == RaftRole.PreCandidate)
            {
                Role = FollowerRole;
                _preVotesGranted.Clear();
            }

            ResetElectionDeadline(now);
        }

        Send(candidate, new RequestVoteResult(granted, PreVote: false));
    }

    private void HandleRequestVoteResult(NodeId voter, long term, RequestVoteResult result, DateTimeOffset now)
    {
        if (Role != RaftRole.Candidate || term != CurrentTerm || !result.VoteGranted || !Configuration.IsVoter(voter))
        {
            return;
        }

        _votesGranted.Add(voter);
        if (_votesGranted.Count >= Quorum)
        {
            BecomeLeader(now);
        }
    }

    private void HandleAppendEntries(NodeId leader, long term, AppendEntries request, DateTimeOffset now)
    {
        // §5.1: reject a stale leader, so it learns the current term and steps down.
        if (term < CurrentTerm)
        {
            Send(leader, new AppendEntriesResult(Success: false, MatchIndex: 0, ConflictIndex: 0, ConflictTerm: 0));
            return;
        }

        // Two leaders in one term cannot happen while votes are durable. Ignore it rather than
        // give up leadership on a forged or corrupted message.
        if (Role == RaftRole.Leader)
        {
            return;
        }

        // §5.2: a candidate that hears from a leader of its term becomes a follower; a follower
        // that hears from its leader waits a full election timeout again.
        if (Role is RaftRole.Candidate or RaftRole.PreCandidate || Leader != leader)
        {
            BecomeFollower(term, leader, now);
        }

        _leaderContact = now;
        ResetElectionDeadline(now);

        // Answer every accepted AppendEntries: the answer is what the leader's CheckQuorum counts.
        // Until log replication (T10) brings the real consistency check, this node keeps only its
        // last log position, so it reports success only when the leader's previous entry is
        // provably that position (or the start of the log) and there is nothing to append.
        var matches = request.Entries.IsEmpty
            && (request.PrevLogIndex == 0 || (request.PrevLogIndex == _lastLogIndex && request.PrevLogTerm == _lastLogTerm));
        Send(leader, new AppendEntriesResult(
            Success: matches,
            MatchIndex: matches ? request.PrevLogIndex : 0,
            ConflictIndex: 0,
            ConflictTerm: 0));
    }

    private void StartElection(DateTimeOffset now)
    {
        ResetElectionDeadline(now);
        if (!Configuration.IsVoter(Self))
        {
            return;
        }

        // A forged or corrupted message can push the term to long.MaxValue. Stop there instead of
        // overflowing to a negative term; the node can still follow and vote.
        if (CurrentTerm == long.MaxValue)
        {
            return;
        }

        // §5.2: increment the term, vote for itself and ask every other voter.
        CurrentTerm = checked(CurrentTerm + 1);
        VotedFor = Self;
        _persistPending = true;
        Role = RaftRole.Candidate;
        Leader = null;
        _preVotesGranted.Clear();
        _votesGranted.Clear();
        _votesGranted.Add(Self);

        if (_votesGranted.Count >= Quorum)
        {
            BecomeLeader(now);
            return;
        }

        var request = new RequestVote(_lastLogIndex, _lastLogTerm, PreVote: false, LeadershipTransfer: false);
        foreach (var voter in Configuration.Voters)
        {
            if (voter != Self)
            {
                Send(voter, request);
            }
        }
    }

    private void BecomeLeader(DateTimeOffset now)
    {
        Role = RaftRole.Leader;
        Leader = Self;
        ResetFollowerContacts(now);
        _votesGranted.Clear();

        // §5.2: announce leadership at once with empty AppendEntries.
        SendHeartbeats(now);
    }

    private void BecomeFollower(long term, NodeId? leader, DateTimeOffset now)
    {
        if (term > CurrentTerm)
        {
            CurrentTerm = term;
            VotedFor = null;
            _persistPending = true;
        }

        // A leader has no running election timer; give it a fresh one when it steps down.
        if (Role == RaftRole.Leader)
        {
            ResetElectionDeadline(now);
        }

        Role = FollowerRole;
        Leader = leader;
        _votesGranted.Clear();
        _preVotesGranted.Clear();
    }

    private void SendHeartbeats(DateTimeOffset now)
    {
        _heartbeatDue = now + _timing.HeartbeatInterval;
        var heartbeat = new AppendEntries(_lastLogIndex, _lastLogTerm, [], LeaderCommit: 0);
        foreach (var member in Configuration.Voters.Union(Configuration.Learners))
        {
            if (member != Self)
            {
                Send(member, heartbeat);
            }
        }
    }

    private bool IsUpToDate(long lastLogIndex, long lastLogTerm) =>
        lastLogTerm > _lastLogTerm || (lastLogTerm == _lastLogTerm && lastLogIndex >= _lastLogIndex);

    private void ResetElectionDeadline(DateTimeOffset now)
    {
        var min = _timing.ElectionTimeoutMin.Ticks;
        var spread = _timing.ElectionTimeoutMax.Ticks - min;
        _electionDeadline = now + TimeSpan.FromTicks(min + _random.NextInt64(spread + 1));
    }

    private void Send(NodeId to, MessageBody body) => Send(to, CurrentTerm, body);

    private void Send(NodeId to, long term, MessageBody body) => _outbox.Add(new OutboundMessage(to, term, body));

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private StepResult TakeResult(RaftStatus before)
    {
        var status = Status;
        if (!_persistPending && _outbox.Count == 0 && status == before)
        {
            return StepResult.None;
        }

        TermAndVote? persist = _persistPending ? new TermAndVote(CurrentTerm, VotedFor) : null;
        var messages = _outbox.ToImmutableArray();
        _outbox.Clear();
        _persistPending = false;
        return new StepResult(persist, messages, status == before ? null : status);
    }
}
