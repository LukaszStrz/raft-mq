namespace RaftMq.Engine;

/// <summary>
/// The client side of client sessions on one node: a client id chosen at start, increasing
/// sequence numbers, and the floor (<c>ackedUpTo</c>) each proposal carries.
/// </summary>
/// <remarks>
/// The floor is the highest sequence at or below which every proposal is settled. Here a proposal
/// is settled once its <see cref="IRaftNode.ProposeAsync"/> call completed, with a result, an
/// exception, or an unknown outcome. Thread-safe: sequences are taken on the event loop, and
/// proposals settle on whichever thread completes them.
/// </remarks>
internal sealed class ProposalClient
{
    private readonly Lock _lock = new();
    private readonly SortedSet<long> _unsettled = [];
    private long _lastSequence;

    /// <summary>
    /// Creates a client with a fresh random id.
    /// </summary>
    public ProposalClient()
        : this(Guid.NewGuid())
    {
    }

    /// <summary>
    /// Creates a client with the given id.
    /// </summary>
    public ProposalClient(Guid clientId) => ClientId = clientId;

    /// <summary>
    /// Gets the client id.
    /// </summary>
    public Guid ClientId { get; }

    /// <summary>
    /// Gets the floor: the highest sequence at or below which every proposal is settled.
    /// </summary>
    public long AckedUpTo
    {
        get
        {
            lock (_lock)
            {
                return _unsettled.Count == 0 ? _lastSequence : _unsettled.Min - 1;
            }
        }
    }

    /// <summary>
    /// Takes the next sequence for a proposal that settles when <paramref name="completion"/>
    /// completes, and returns its header.
    /// </summary>
    public ProposalHeader Next(Task completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        ProposalHeader header;
        lock (_lock)
        {
            var sequence = ++_lastSequence;
            _unsettled.Add(sequence);
            header = new ProposalHeader(new ProposalId(ClientId, sequence), _unsettled.Min - 1);
        }

        _ = completion.ContinueWith(
            static (_, state) =>
            {
                var (client, sequence) = ((ProposalClient, long))state!;
                client.Settle(sequence);
            },
            (this, header.Id.Sequence),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return header;
    }

    private void Settle(long sequence)
    {
        lock (_lock)
        {
            _unsettled.Remove(sequence);
        }
    }
}
