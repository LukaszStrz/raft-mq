using RaftMq.Engine;

namespace RaftMq.Tests.Simulation;

/// <summary>
/// A simulated client process: it numbers its proposals, waits for their results, gives up on a
/// proposal after the retry window, and sends a floor (<c>ackedUpTo</c>) that only passes
/// proposals it got the result of or gave up on.
/// </summary>
internal sealed class SimClient(Guid id)
{
    private readonly SortedDictionary<long, Proposal> _waiting = [];
    private readonly Dictionary<long, Proposal> _received = [];
    private long _lastSequence;

    public Guid Id { get; } = id;

    public long AckedUpTo => _waiting.Count == 0 ? _lastSequence : _waiting.Keys.First() - 1;

    public ProposalHeader Next(byte[] command, DateTimeOffset now)
    {
        var sequence = ++_lastSequence;
        _waiting.Add(sequence, new Proposal(command, now));
        return new ProposalHeader(new ProposalId(Id, sequence), AckedUpTo);
    }

    /// <summary>
    /// Gets the proposals first made after <paramref name="since"/>, waiting or not, which the
    /// client may still send again.
    /// </summary>
    public List<(long Sequence, byte[] Command)> Recent(DateTimeOffset since) =>
        [.. _waiting.Concat(_received).Where(p => p.Value.First > since).OrderBy(p => p.Key).Select(p => (p.Key, p.Value.Command))];

    public void Received(long sequence)
    {
        if (_waiting.Remove(sequence, out var proposal))
        {
            _received[sequence] = proposal;
        }
    }

    public bool IsSettled(long sequence) => sequence <= _lastSequence && !_waiting.ContainsKey(sequence);

    /// <summary>
    /// Gives up on the proposals first made at or before <paramref name="before"/>: their outcome
    /// stays unknown, and the floor may pass them.
    /// </summary>
    public void GiveUp(DateTimeOffset before)
    {
        foreach (var sequence in _waiting.Where(p => p.Value.First <= before).Select(p => p.Key).ToList())
        {
            _waiting.Remove(sequence);
        }

        foreach (var sequence in _received.Where(p => p.Value.First <= before).Select(p => p.Key).ToList())
        {
            _received.Remove(sequence);
        }
    }

    private sealed record Proposal(byte[] Command, DateTimeOffset First);
}
