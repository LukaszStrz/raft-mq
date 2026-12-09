namespace RaftMq.Transport.InMemory;

/// <summary>
/// The random network faults an <see cref="InMemoryTransportHub"/> injects into every message it
/// carries: loss, delay, duplication and reordering. Partitions and paused nodes are set on the hub
/// itself, because they are scenario steps rather than background noise.
/// </summary>
/// <remarks>
/// <para>
/// Every decision is drawn from the hub's injected <see cref="Random"/> and every delay is measured
/// on its <see cref="TimeProvider"/>, so the same seed, the same sends and the same clock steps give
/// the same deliveries.
/// </para>
/// <para>
/// For each message, and independently for each recipient of a broadcast, the hub first draws loss.
/// A message that is not lost is delivered after a delay drawn uniformly from
/// [<see cref="MinDelay"/>, <see cref="MaxDelay"/>]. Delayed messages on the same link (sender to
/// recipient) still arrive in the order they were sent, unless the message is picked for
/// reordering with <see cref="ReorderProbability"/>: then it keeps its own delay and may overtake
/// earlier messages. With <see cref="DuplicateProbability"/>, a second copy is delivered, with its
/// own delay and reordering draw.
/// </para>
/// </remarks>
public sealed record FaultPolicy
{
    private readonly double _lossProbability;
    private readonly double _duplicateProbability;
    private readonly double _reorderProbability;
    private readonly TimeSpan _minDelay;
    private readonly TimeSpan _maxDelay;

    /// <summary>
    /// Gets the policy that injects no faults: every message is delivered once, immediately and in order.
    /// </summary>
    public static FaultPolicy None { get; } = new();

    /// <summary>
    /// Gets the probability, from 0 to 1, that a message is lost.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not between 0 and 1.</exception>
    public double LossProbability
    {
        get => _lossProbability;
        init => _lossProbability = CheckProbability(value);
    }

    /// <summary>
    /// Gets the probability, from 0 to 1, that a delivered message is delivered a second time.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not between 0 and 1.</exception>
    public double DuplicateProbability
    {
        get => _duplicateProbability;
        init => _duplicateProbability = CheckProbability(value);
    }

    /// <summary>
    /// Gets the probability, from 0 to 1, that a delayed message may overtake earlier messages on
    /// its link. It has no effect while <see cref="MaxDelay"/> is zero.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not between 0 and 1.</exception>
    public double ReorderProbability
    {
        get => _reorderProbability;
        init => _reorderProbability = CheckProbability(value);
    }

    /// <summary>
    /// Gets the shortest delay before a message is delivered.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan MinDelay
    {
        get => _minDelay;
        init => _minDelay = CheckDelay(value);
    }

    /// <summary>
    /// Gets the longest delay before a message is delivered. It must not be less than
    /// <see cref="MinDelay"/>; the hub checks that when the policy is assigned.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan MaxDelay
    {
        get => _maxDelay;
        init => _maxDelay = CheckDelay(value);
    }

    /// <summary>
    /// Gets a value indicating whether this policy injects no faults at all.
    /// </summary>
    public bool IsFaultFree =>
        _lossProbability == 0 && _duplicateProbability == 0 && _maxDelay == TimeSpan.Zero;

    internal void Validate()
    {
        if (_maxDelay < _minDelay)
        {
            throw new ArgumentException(
                $"{nameof(MaxDelay)} ({_maxDelay}) must not be less than {nameof(MinDelay)} ({_minDelay}).");
        }
    }

    private static double CheckProbability(double value, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        if (!(value >= 0 && value <= 1))
        {
            throw new ArgumentOutOfRangeException(name, value, "A probability must be between 0 and 1.");
        }

        return value;
    }

    private static TimeSpan CheckDelay(TimeSpan value, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero, name);
        return value;
    }
}
