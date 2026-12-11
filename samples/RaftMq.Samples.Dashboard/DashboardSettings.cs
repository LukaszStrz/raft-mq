using System.Globalization;

namespace RaftMq.Samples.Dashboard;

/// <summary>
/// The dashboard's settings, read from configuration, usually command-line options such as
/// <c>--cluster demo</c>. The cluster name and broker are passed on to every node it starts.
/// </summary>
internal sealed record DashboardSettings
{
    /// <summary>The number of nodes "Start cluster" spawns: the members <c>ExpectInitialMembers(3)</c> waits for.</summary>
    public const int InitialClusterSize = 3;

    public required string Cluster { get; init; }

    /// <summary>The broker connection string passed to each node, or <see langword="null"/> for the node's default.</summary>
    public string? RabbitMq { get; init; }

    /// <summary>The path of <c>RaftMq.Samples.Node.dll</c>.</summary>
    public required string NodeAssembly { get; init; }

    /// <summary>How long a graceful stop waits for a node to exit after it has left, before killing it.</summary>
    public required TimeSpan StopTimeout { get; init; }

    public static DashboardSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new DashboardSettings
        {
            Cluster = configuration["cluster"] is { Length: > 0 } cluster ? cluster : "demo",
            RabbitMq = configuration["rabbitmq"] is { Length: > 0 } uri ? uri : null,
            NodeAssembly = configuration["node-assembly"] is { Length: > 0 } assembly
                ? Path.GetFullPath(assembly)
                : Path.Combine(AppContext.BaseDirectory, "RaftMq.Samples.Node.dll"),
            StopTimeout = configuration["stop-timeout"] is { Length: > 0 } seconds
                ? TimeSpan.FromSeconds(double.Parse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture))
                : TimeSpan.FromSeconds(30),
        };
    }
}
