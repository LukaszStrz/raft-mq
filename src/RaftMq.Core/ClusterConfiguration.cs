using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace RaftMq;

/// <summary>
/// The Raft cluster configuration: which nodes vote, which receive the log without voting, and
/// which ids were removed and may never return. Instances are immutable.
/// </summary>
/// <remarks>
/// A node is never both a voter and a learner, and a tombstoned id is never a voter or a learner.
/// The sets are sorted by <see cref="NodeId"/> order, so every node enumerates them the same way.
/// </remarks>
public sealed class ClusterConfiguration : IEquatable<ClusterConfiguration>
{
    /// <summary>
    /// Creates a cluster configuration.
    /// </summary>
    /// <param name="voters">The nodes that vote and count toward quorum.</param>
    /// <param name="learners">The nodes that receive the log but do not vote.</param>
    /// <param name="tombstones">Every node id ever removed from the cluster.</param>
    /// <exception cref="ArgumentException">
    /// A node is both a voter and a learner, a voter or learner is tombstoned, or an id is the
    /// all-zero <c>default</c> value.
    /// </exception>
    public ClusterConfiguration(IEnumerable<NodeId> voters, IEnumerable<NodeId> learners, IEnumerable<NodeId> tombstones)
    {
        ArgumentNullException.ThrowIfNull(voters);
        ArgumentNullException.ThrowIfNull(learners);
        ArgumentNullException.ThrowIfNull(tombstones);

        Voters = ToSet(voters, nameof(voters));
        Learners = ToSet(learners, nameof(learners));
        Tombstones = ToSet(tombstones, nameof(tombstones));

        foreach (var learner in Learners)
        {
            if (Voters.Contains(learner))
            {
                throw new ArgumentException($"Node {learner} cannot be both a voter and a learner.", nameof(learners));
            }
        }

        foreach (var voter in Voters)
        {
            if (Tombstones.Contains(voter))
            {
                throw new ArgumentException($"Node {voter} is tombstoned and cannot be a voter.", nameof(voters));
            }
        }

        foreach (var learner in Learners)
        {
            if (Tombstones.Contains(learner))
            {
                throw new ArgumentException($"Node {learner} is tombstoned and cannot be a learner.", nameof(learners));
            }
        }
    }

    /// <summary>
    /// Gets the configuration with no voters, learners or tombstones.
    /// </summary>
    public static ClusterConfiguration Empty { get; } = new([], [], []);

    /// <summary>
    /// Gets the nodes that vote and count toward quorum, in <see cref="NodeId"/> order.
    /// </summary>
    public ImmutableSortedSet<NodeId> Voters { get; }

    /// <summary>
    /// Gets the nodes that receive the log but do not vote, in <see cref="NodeId"/> order.
    /// </summary>
    public ImmutableSortedSet<NodeId> Learners { get; }

    /// <summary>
    /// Gets every node id ever removed from the cluster, in <see cref="NodeId"/> order. A
    /// tombstoned id is never added back.
    /// </summary>
    public ImmutableSortedSet<NodeId> Tombstones { get; }

    /// <summary>
    /// Returns whether the node votes in this configuration.
    /// </summary>
    /// <param name="node">The node to check.</param>
    /// <returns><see langword="true"/> if <paramref name="node"/> is a voter.</returns>
    public bool IsVoter(NodeId node) => Voters.Contains(node);

    /// <summary>
    /// Returns whether the node is a learner in this configuration.
    /// </summary>
    /// <param name="node">The node to check.</param>
    /// <returns><see langword="true"/> if <paramref name="node"/> is a learner.</returns>
    public bool IsLearner(NodeId node) => Learners.Contains(node);

    /// <summary>
    /// Returns whether the node is a voter or a learner in this configuration.
    /// </summary>
    /// <param name="node">The node to check.</param>
    /// <returns><see langword="true"/> if <paramref name="node"/> is a member.</returns>
    public bool IsMember(NodeId node) => IsVoter(node) || IsLearner(node);

    /// <summary>
    /// Returns whether the node id was removed from the cluster and may never return.
    /// </summary>
    /// <param name="node">The node to check.</param>
    /// <returns><see langword="true"/> if <paramref name="node"/> is tombstoned.</returns>
    public bool IsTombstoned(NodeId node) => Tombstones.Contains(node);

    /// <inheritdoc/>
    public bool Equals([NotNullWhen(true)] ClusterConfiguration? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (Voters.SetEquals(other.Voters) && Learners.SetEquals(other.Learners) && Tombstones.SetEquals(other.Tombstones)));

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj) => Equals(obj as ClusterConfiguration);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        foreach (var set in (ReadOnlySpan<ImmutableSortedSet<NodeId>>)[Voters, Learners, Tombstones])
        {
            hash.Add(set.Count);
            foreach (var id in set)
            {
                hash.Add(id);
            }
        }

        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"Voters [{string.Join(", ", Voters)}], learners [{string.Join(", ", Learners)}], {Tombstones.Count} tombstones";

    private static ImmutableSortedSet<NodeId> ToSet(IEnumerable<NodeId> ids, string paramName)
    {
        var set = ids.ToImmutableSortedSet();
        if (set.Contains(default))
        {
            throw new ArgumentException("The all-zero node id is not valid.", paramName);
        }

        return set;
    }
}
