using RaftMq.Engine;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// A simulated client process over the engine's own <see cref="ProposalClient"/>. Every attempt
/// ends at once with an unknown outcome, as if each call timed out, so a proposal stays retryable
/// for the retry window after its last attempt. The client learns a proposal's outcome when some
/// node applies it, which settles it.
/// </summary>
internal sealed class SimClient(Guid id, TimeSpan retryWindow, TimeProvider time)
{
    private readonly ProposalClient _client = new(id, retryWindow, time);
    private readonly SortedDictionary<long, byte[]> _commands = [];

    public Guid Id => _client.ClientId;

    public ProposalHeader Next(byte[] command)
    {
        var header = _client.Begin();
        _client.End(header.Id.Sequence, outcomeKnown: false);
        _commands.Add(header.Id.Sequence, command);
        return header;
    }

    /// <summary>
    /// Gets the proposals the client may still retry, in sequence order.
    /// </summary>
    public List<(ProposalId Id, byte[] Command)> Retryable()
    {
        foreach (var sequence in _commands.Keys.Where(_client.IsSettled).ToList())
        {
            _commands.Remove(sequence);
        }

        return [.. _commands.Select(c => (new ProposalId(Id, c.Key), c.Value))];
    }

    /// <summary>
    /// Starts a retry of <paramref name="proposal"/>, which ends at once; <see langword="null"/>
    /// if the proposal is settled.
    /// </summary>
    public ProposalHeader? Retry(ProposalId proposal)
    {
        if (!_client.TryRetry(proposal, out var header))
        {
            return null;
        }

        _client.End(proposal.Sequence, outcomeKnown: false);
        return header;
    }

    /// <summary>
    /// The client got the outcome of the proposal with <paramref name="sequence"/>.
    /// </summary>
    public void Received(long sequence)
    {
        if (_client.TryRetry(new ProposalId(Id, sequence), out _))
        {
            _client.End(sequence, outcomeKnown: true);
        }
    }

    public bool IsSettled(long sequence) => _client.IsSettled(sequence);
}
