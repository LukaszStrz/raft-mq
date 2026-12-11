using System.Diagnostics.CodeAnalysis;

namespace RaftMq;

/// <summary>
/// How a node that has no stored cluster configuration forms the cluster's first configuration.
/// A node that finds a stored configuration resumes with it and ignores the bootstrap mode.
/// </summary>
public abstract class BootstrapMode
{
    private protected BootstrapMode()
    {
    }

    /// <summary>
    /// Gets the mode for development and tests with exactly one node: the node bootstraps at once
    /// as a one-node cluster in which it is the only voter, and so elects itself.
    /// </summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "The spec names the mode Single, after the one node it bootstraps.")]
    public static BootstrapMode Single { get; } = new SingleBootstrapMode();

    /// <summary>
    /// Gets the mode for production, and the default: the node waits until it has heard
    /// <paramref name="count"/> nodes of the cluster, and the <paramref name="count"/> lowest node
    /// ids among the nodes that are starting form the first configuration through a two-phase
    /// handshake that never forms two clusters with a node in common. A node that hears an existing
    /// leader joins its cluster instead.
    /// </summary>
    /// <param name="count">How many nodes form the first configuration, at least 1.</param>
    /// <returns>The mode.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    public static BootstrapMode ExpectInitialMembers(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return new ExpectInitialMembersMode(count);
    }

    /// <summary>
    /// The handshake mode with its member count.
    /// </summary>
    internal sealed class ExpectInitialMembersMode(int count) : BootstrapMode
    {
        public int Count { get; } = count;

        public override string ToString() => $"{nameof(ExpectInitialMembers)}({Count})";
    }

    private sealed class SingleBootstrapMode : BootstrapMode
    {
        public override string ToString() => nameof(Single);
    }
}
