using System.Globalization;
using RaftMq.Hosting;
using RaftMq.Transport;
using RaftMq.Transport.RabbitMQ;

namespace RaftMq.Samples.Node;

/// <summary>
/// Builds the sample node: one hosted Raft node with <see cref="KeyValueStateMachine"/> over RabbitMQ,
/// and its control endpoint on 127.0.0.1.
/// </summary>
internal static partial class NodeApp
{
    /// <summary>The discovery metadata key that carries the control endpoint's URL.</summary>
    public const string ControlUrlMetadataKey = "controlUrl";

    /// <summary>The Host headers the control endpoint accepts when <c>AllowedHosts</c> is not configured.</summary>
    public static readonly string[] LocalHosts = ["127.0.0.1", "localhost", "[::1]"];

    /// <summary>
    /// Builds the app from command-line <paramref name="args"/>. Tests pass
    /// <paramref name="transport"/> to replace RabbitMQ and <paramref name="configure"/> to change the
    /// node's options after the settings are applied.
    /// </summary>
    public static WebApplication Build(
        string[] args,
        Func<IServiceProvider, ITransport>? transport = null,
        Action<RaftMqOptions>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        var settings = NodeSettings.From(builder.Configuration);
        var controlUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{settings.ResolvePort()}");
        builder.WebHost.UseUrls(controlUrl);

        // Against DNS rebinding: only loopback Host headers, unless --AllowedHosts says otherwise.
        builder.UseDefaultAllowedHosts(LocalHosts);

        // OpenTelemetry (the RaftMq meter and activity source included) and health checks. Telemetry is
        // exported only when OTEL_EXPORTER_OTLP_ENDPOINT is set, as the dashboard passes on under Aspire.
        builder.AddServiceDefaults();
        builder.Services.AddHealthChecks().AddRaftMqHealthCheck();
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, ControlJsonContext.Default));

        var networkSwitch = new NetworkSwitch();
        builder.Services.AddSingleton(networkSwitch);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(new ControlEndpoint(controlUrl));
        if (settings.ParentProcessId is { } parentProcessId)
        {
            builder.Services.AddHostedService(provider => new ParentProcessWatcher(
                parentProcessId,
                provider.GetRequiredService<IHostApplicationLifetime>(),
                provider.GetRequiredService<ILogger<ParentProcessWatcher>>()));
        }

        var raft = builder.Services
            .AddRaftMq(options =>
            {
                options.ClusterName = settings.Cluster;
                options.NodeId = settings.NodeId;
                options.Bootstrap = settings.Bootstrap;
                options.LeaveOnShutdown = settings.LeaveOnShutdown;
                options.Metadata[ControlUrlMetadataKey] = controlUrl;
                configure?.Invoke(options);
            })
            .UseStateMachine<KeyValueStateMachine>();

        var inner = transport ?? (provider => new RabbitMqTransport(
            new RabbitMqTransportOptions { ConnectionString = settings.RabbitMq },
            provider.GetRequiredService<ILogger<RabbitMqTransport>>()));
        raft.UseTransport(provider => networkSwitch.Wrap(inner(provider)));

        if (settings.Storage is { } directory)
        {
            raft.UseFileStorage(directory);
        }
        else
        {
            raft.UseInMemoryStorage();
        }

        var app = builder.Build();
        app.MapControlEndpoints();
        app.MapDefaultEndpoints();
        app.Lifetime.ApplicationStarted.Register(() => LogControlEndpoint(app.Logger, controlUrl));
        return app;
    }

    /// <summary>One line the dashboard, and a person, can read to find this node's control endpoint.</summary>
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Control endpoint: {ControlUrl}")]
    private static partial void LogControlEndpoint(ILogger logger, string controlUrl);
}

/// <summary>The URL of this node's control endpoint.</summary>
internal sealed record ControlEndpoint(string Url);
