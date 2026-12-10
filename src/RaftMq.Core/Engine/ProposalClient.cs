namespace RaftMq.Engine;

/// <summary>
/// The client side of client sessions on one node: a client id chosen at start, increasing
/// sequence numbers, and the floor (<c>ackedUpTo</c>) each proposal carries.
/// </summary>
/// <remarks>
/// <para>
/// Each call that proposes a command under a sequence is an <em>attempt</em>: the first call, and
/// every retry with the same <see cref="ProposalId"/>. An attempt starts with <see cref="Begin"/>
/// or <see cref="TryRetry"/> and ends with <see cref="End"/>, which says whether its outcome is
/// known (a result, or the exception the state machine threw for the command) or not.
/// </para>
/// <para>
/// A sequence is <em>settled</em> once no attempt is in flight and either an attempt's outcome
/// was known, or the retry window has passed since the last attempt ended. A settled sequence
/// never becomes unsettled: it cannot be retried. The floor is the highest sequence at or below
/// which every sequence is settled; replicated client sessions skip any entry at or below it, so
/// an abandoned proposal that commits later is not applied.
/// </para>
/// <para>
/// Thread-safe. Time is the <see cref="TimeProvider"/>'s monotonic timestamp, so wall-clock jumps
/// do not shorten or stretch the window.
/// </para>
/// </remarks>
internal sealed class ProposalClient
{
    private readonly Lock _lock = new();
    private readonly SortedDictionary<long, Attempts> _unsettled = [];
    private readonly TimeSpan _retryWindow;
    private readonly TimeProvider _time;
    private long _lastSequence;

    /// <summary>
    /// Creates a client with a fresh random id.
    /// </summary>
    /// <param name="retryWindow">How long after its last attempt ended an unknown outcome may be retried.</param>
    /// <param name="time">The clock for the retry window.</param>
    public ProposalClient(TimeSpan retryWindow, TimeProvider time)
        : this(Guid.NewGuid(), retryWindow, time)
    {
    }

    /// <summary>
    /// Creates a client with the given id.
    /// </summary>
    /// <param name="clientId">The client id.</param>
    /// <param name="retryWindow">How long after its last attempt ended an unknown outcome may be retried.</param>
    /// <param name="time">The clock for the retry window.</param>
    public ProposalClient(Guid clientId, TimeSpan retryWindow, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retryWindow, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(time);
        ClientId = clientId;
        _retryWindow = retryWindow;
        _time = time;
    }

    /// <summary>
    /// Gets the client id.
    /// </summary>
    public Guid ClientId { get; }

    /// <summary>
    /// Gets the floor: the highest sequence at or below which every sequence is settled.
    /// </summary>
    public long AckedUpTo
    {
        get
        {
            lock (_lock)
            {
                return Floor(_time.GetTimestamp());
            }
        }
    }

    /// <summary>
    /// Takes the next sequence and starts its first attempt.
    /// </summary>
    /// <returns>The header for the proposal.</returns>
    public ProposalHeader Begin()
    {
        lock (_lock)
        {
            var sequence = ++_lastSequence;
            _unsettled.Add(sequence, new Attempts { InFlight = 1 });
            return new ProposalHeader(new ProposalId(ClientId, sequence), Floor(_time.GetTimestamp()));
        }
    }

    /// <summary>
    /// Starts another attempt of a proposal this client made, if it is not settled.
    /// </summary>
    /// <param name="id">The proposal to retry.</param>
    /// <param name="header">The header for the retry: the same id, and the current floor.</param>
    /// <returns><see langword="false"/> if the proposal is settled and must not be retried.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> was not made by this client.</exception>
    public bool TryRetry(ProposalId id, out ProposalHeader header)
    {
        header = default;
        lock (_lock)
        {
            if (id.ClientId != ClientId || id.Sequence > _lastSequence)
            {
                throw new ArgumentException(
                    $"Proposal {id} was not made by this node since it started; only an id from this node's ProposalOutcomeUnknownException can be retried.",
                    nameof(id));
            }

            var now = _time.GetTimestamp();
            if (!_unsettled.TryGetValue(id.Sequence, out var attempts) || IsSettled(attempts, now))
            {
                return false;
            }

            attempts.InFlight++;
            header = new ProposalHeader(id, Floor(now));
            return true;
        }
    }

    /// <summary>
    /// Ends an attempt of the proposal with <paramref name="sequence"/>.
    /// </summary>
    /// <param name="sequence">The proposal's sequence.</param>
    /// <param name="outcomeKnown">
    /// Whether the attempt's caller learned the outcome, or knows the command was never proposed.
    /// </param>
    public void End(long sequence, bool outcomeKnown)
    {
        lock (_lock)
        {
            if (!_unsettled.TryGetValue(sequence, out var attempts) || attempts.InFlight == 0)
            {
                return;
            }

            attempts.InFlight--;
            attempts.Known |= outcomeKnown;
            attempts.LastEnded = _time.GetTimestamp();
            if (attempts.InFlight == 0 && attempts.Known)
            {
                _unsettled.Remove(sequence);
            }
        }
    }

    /// <summary>
    /// Returns whether the proposal with <paramref name="sequence"/> is settled.
    /// </summary>
    public bool IsSettled(long sequence)
    {
        lock (_lock)
        {
            return sequence <= _lastSequence
                && (!_unsettled.TryGetValue(sequence, out var attempts) || IsSettled(attempts, _time.GetTimestamp()));
        }
    }

    private bool IsSettled(Attempts attempts, long now) =>
        attempts.InFlight == 0 && (attempts.Known || _time.GetElapsedTime(attempts.LastEnded, now) >= _retryWindow);

    private long Floor(long now)
    {
        // Settled sequences leave from the front only; the first unsettled one bounds the floor.
        while (_unsettled.Count > 0)
        {
            var (sequence, attempts) = _unsettled.First();
            if (!IsSettled(attempts, now))
            {
                return sequence - 1;
            }

            _unsettled.Remove(sequence);
        }

        return _lastSequence;
    }

    private sealed class Attempts
    {
        public int InFlight { get; set; }

        public bool Known { get; set; }

        public long LastEnded { get; set; }
    }
}
