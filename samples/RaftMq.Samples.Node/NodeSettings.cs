using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using RaftMq.Transport.RabbitMQ;

namespace RaftMq.Samples.Node;

/// <summary>
/// The node's settings, read from configuration, usually command-line options such as
/// <c>--cluster demo</c>.
/// </summary>
internal sealed record NodeSettings
{
    public required string Cluster { get; init; }

    /// <summary>
    /// The configured node id, or <see langword="null"/> for the host to choose one. With file storage
    /// the host keeps the id in the storage directory, so a restarted node resumes as the same member.
    /// </summary>
    public NodeId? NodeId { get; init; }

    public required string RabbitMq { get; init; }

    /// <summary>The control endpoint's port on 127.0.0.1; 0 picks a free one.</summary>
    public required int Port { get; init; }

    public required BootstrapMode Bootstrap { get; init; }

    /// <summary>The file storage directory, or <see langword="null"/> for in-memory storage.</summary>
    public string? Storage { get; init; }

    public required bool LeaveOnShutdown { get; init; }

    /// <summary>
    /// The id of a process this node stops with, or <see langword="null"/>. The dashboard passes its own,
    /// so its node processes stop when it exits, even when it crashes.
    /// </summary>
    public int? ParentProcessId { get; init; }

    public static NodeSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var storage = configuration["storage"];
        storage = string.IsNullOrWhiteSpace(storage) ? null : Path.GetFullPath(storage);
        var nodeId = configuration["node-id"];
        return new NodeSettings
        {
            Cluster = configuration["cluster"] is { Length: > 0 } cluster ? cluster : "demo",
            NodeId = string.IsNullOrWhiteSpace(nodeId) ? null : RaftMq.NodeId.Parse(nodeId),
            RabbitMq = configuration["rabbitmq"] is { Length: > 0 } uri ? uri : RabbitMqTransportOptions.DefaultConnectionString,
            Port = configuration["port"] is { Length: > 0 } port ? int.Parse(port, CultureInfo.InvariantCulture) : 0,
            Bootstrap = ParseBootstrap(configuration["bootstrap"]),
            Storage = storage,

            // A node with file storage keeps its id and state over a restart, which a leave on every
            // shutdown would throw away (a member that left is removed for good). So it stays a member
            // by default; POST /leave still leaves.
            LeaveOnShutdown = configuration["leave-on-shutdown"] is { Length: > 0 } leave
                ? bool.Parse(leave)
                : storage is null,
            ParentProcessId = configuration["parent-pid"] is { Length: > 0 } parent
                ? int.Parse(parent, NumberStyles.None, CultureInfo.InvariantCulture)
                : null,
        };
    }

    /// <summary>Returns <see cref="Port"/>, or a free port on 127.0.0.1 when it is 0.</summary>
    public int ResolvePort()
    {
        if (Port != 0)
        {
            return Port;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static BootstrapMode ParseBootstrap(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return BootstrapMode.ExpectInitialMembers(3);
        }

        if (string.Equals(value, "single", StringComparison.OrdinalIgnoreCase))
        {
            return BootstrapMode.Single;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= 1
            ? BootstrapMode.ExpectInitialMembers(count)
            : throw new FormatException($"--bootstrap must be 'single' or a member count of at least 1, not '{value}'.");
    }
}
