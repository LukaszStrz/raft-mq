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

    private sealed class SingleBootstrapMode : BootstrapMode
    {
        public override string ToString() => nameof(Single);
    }
}
