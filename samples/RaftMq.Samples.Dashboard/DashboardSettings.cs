using System.Globalization;
using RaftMq.Transport.RabbitMQ;

namespace RaftMq.Samples.Dashboard;

/// <summary>
/// The dashboard's settings, read from configuration, usually command-line options such as
/// <c>--cluster demo</c>. The cluster name and broker are passed on to every node it starts.
/// </summary>
internal sealed record DashboardSettings
{
    /// <summary>The number of nodes "Start cluster" spawns: the members <c>ExpectInitialMembers(3)</c> waits for.</summary>
    public const int InitialClusterSize = 3;

    /// <summary>The name of the RabbitMQ resource in the Aspire AppHost, and so of its connection string.</summary>
    public const string AspireConnectionName = "rabbitmq";

    /// <summary>
    /// The Host headers the dashboard accepts when <c>AllowedHosts</c> is not configured. <c>*.localhost</c>
    /// covers names such as <c>dashboard.dev.localhost</c> that Aspire can serve resources on.
    /// </summary>
    public static readonly string[] LocalHosts = ["localhost", "*.localhost", "127.0.0.1", "[::1]"];

    public required string Cluster { get; init; }

    /// <summary>
    /// The broker connection string passed to each node, or <see langword="null"/> for the node's default:
    /// <c>--rabbitmq</c>, else the <c>rabbitmq</c> connection string Aspire injects
    /// (<c>ConnectionStrings__rabbitmq</c>).
    /// </summary>
    public string? RabbitMq { get; init; }

    /// <summary>The path of <c>RaftMq.Samples.Node.dll</c>.</summary>
    public required string NodeAssembly { get; init; }

    /// <summary>How long a graceful stop waits for a node to exit after it has left, before killing it.</summary>
    public required TimeSpan StopTimeout { get; init; }

    /// <summary>How often the monitor polls every node's status; it also polls at once when a node process changes.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The RabbitMQ management UI the dashboard links to, or <see langword="null"/> for no link.</summary>
    public Uri? RabbitMqManagement { get; init; }

    /// <summary>The broker the dashboard's passive observer connects to: the one the nodes use.</summary>
    public string ObserverConnectionString => RabbitMq ?? RabbitMqTransportOptions.DefaultConnectionString;

    public static DashboardSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var rabbitMq = configuration["rabbitmq"] is { Length: > 0 } uri
            ? uri
            : configuration.GetConnectionString(AspireConnectionName) is { Length: > 0 } injected ? injected : null;
        return new DashboardSettings
        {
            Cluster = configuration["cluster"] is { Length: > 0 } cluster ? cluster : "demo",
            RabbitMq = rabbitMq,
            NodeAssembly = configuration["node-assembly"] is { Length: > 0 } assembly
                ? Path.GetFullPath(assembly)
                : Path.Combine(AppContext.BaseDirectory, "RaftMq.Samples.Node.dll"),
            StopTimeout = configuration["stop-timeout"] is { Length: > 0 } seconds
                ? TimeSpan.FromSeconds(double.Parse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture))
                : TimeSpan.FromSeconds(30),
            PollInterval = configuration["poll-interval"] is { Length: > 0 } poll
                ? TimeSpan.FromSeconds(double.Parse(poll, NumberStyles.Float, CultureInfo.InvariantCulture))
                : TimeSpan.FromSeconds(1),
            RabbitMqManagement = configuration["rabbitmq-management"] is { Length: > 0 } management
                ? new Uri(management, UriKind.Absolute)
                : DefaultManagement(rabbitMq),
        };
    }

    /// <summary>The management UI next to the broker: the same host, port 15672 (the management plugin's default).</summary>
    internal static Uri? DefaultManagement(string? rabbitMq) =>
        Uri.TryCreate(rabbitMq is { Length: > 0 } ? rabbitMq : RabbitMqTransportOptions.DefaultConnectionString, UriKind.Absolute, out var broker)
            && broker.Host.Length > 0
            ? new UriBuilder(Uri.UriSchemeHttp, broker.Host, 15672).Uri
            : null;
}
