using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace RaftMq;

/// <summary>
/// Identifies a proposal for exactly-once apply: the proposing client's id plus a sequence number
/// that the client assigns in increasing order.
/// </summary>
/// <remarks>
/// Each node process picks a fresh random client id when it starts, so a restarted node never
/// reuses old sequence numbers. Re-proposing with the same id never applies the command twice.
/// </remarks>
public readonly struct ProposalId : IEquatable<ProposalId>
{
    /// <summary>
    /// Creates a proposal id.
    /// </summary>
    /// <param name="clientId">The id of the proposing client. Must not be <see cref="Guid.Empty"/>.</param>
    /// <param name="sequence">The client's sequence number for this proposal, starting at 1.</param>
    /// <exception cref="ArgumentException"><paramref name="clientId"/> is <see cref="Guid.Empty"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> is less than 1.</exception>
    public ProposalId(Guid clientId, long sequence)
    {
        if (clientId == Guid.Empty)
        {
            throw new ArgumentException("The client id must not be empty.", nameof(clientId));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);

        ClientId = clientId;
        Sequence = sequence;
    }

    /// <summary>
    /// Gets the id of the client that made the proposal.
    /// </summary>
    public Guid ClientId { get; }

    /// <summary>
    /// Gets the client's sequence number for the proposal.
    /// </summary>
    public long Sequence { get; }

    /// <inheritdoc/>
    public bool Equals(ProposalId other) => ClientId == other.ClientId && Sequence == other.Sequence;

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj) => obj is ProposalId other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(ClientId, Sequence);

    /// <summary>
    /// Returns the proposal id as <c>clientId/sequence</c>.
    /// </summary>
    /// <returns>The text form of the proposal id.</returns>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{ClientId:N}/{Sequence}");

    /// <summary>Returns whether two proposal ids are equal.</summary>
    /// <param name="left">The first proposal id.</param>
    /// <param name="right">The second proposal id.</param>
    /// <returns><see langword="true"/> if the ids are equal.</returns>
    public static bool operator ==(ProposalId left, ProposalId right) => left.Equals(right);

    /// <summary>Returns whether two proposal ids differ.</summary>
    /// <param name="left">The first proposal id.</param>
    /// <param name="right">The second proposal id.</param>
    /// <returns><see langword="true"/> if the ids differ.</returns>
    public static bool operator !=(ProposalId left, ProposalId right) => !left.Equals(right);
}
