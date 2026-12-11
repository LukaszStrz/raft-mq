using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using RaftMq;
using RaftMq.Transport.RabbitMQ;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The sample apps' Aspire service defaults: OpenTelemetry logs, metrics and traces (including the
/// <c>RaftMq</c> meter and activity source, and the RabbitMQ transport's meter) and health check endpoints.
/// </summary>
/// <remarks>
/// The OTLP exporter only turns on when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, as Aspire does, so a
/// plain <c>dotnet run</c> exports nothing. There is no HTTP resilience handler on purpose: the dashboard
/// shows a failed stop or kill call as it happened, and a retry would hide it or repeat it.
/// </remarks>
public static class ServiceDefaultsExtensions
{
    /// <summary>The liveness endpoint: the app is up, whatever its health checks say.</summary>
    public const string AlivePath = "/alive";

    /// <summary>The health endpoint: every registered health check.</summary>
    public const string HealthPath = "/health";

    private const string LiveTag = "live";

    /// <summary>Adds OpenTelemetry and the default health checks.</summary>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ConfigureOpenTelemetry();
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), [LiveTag]);
        return builder;
    }

    /// <summary>
    /// Logs, metrics and traces through OpenTelemetry: ASP.NET Core, HttpClient, the runtime, and the
    /// <c>RaftMq</c> meter and activity source (<see cref="RaftMqDiagnostics"/>).
    /// </summary>
    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter(RaftMqDiagnostics.MeterName)
                .AddMeter(RabbitMqTransport.MeterName))
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddSource(RaftMqDiagnostics.ActivitySourceName)
                .AddAspNetCoreInstrumentation(aspNetCore =>
                {
                    aspNetCore.Filter = context => !IsPoll(context.Request.Method, context.Request.Path.Value);

                    // The live view pushes a render over the Blazor circuit's SignalR hub every second.
                    aspNetCore.EnableAspNetCoreSignalRSupport = false;
                })
                .AddHttpClientInstrumentation(http => http.FilterHttpRequestMessage = request =>
                    !IsPoll(request.Method.Method, request.RequestUri?.AbsolutePath)));

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>
    /// Requests left out of traces, because they repeat every second and would bury the Raft traces:
    /// health probes, and the dashboard's polls of every node's <c>GET /status</c> and <c>GET /kv</c>.
    /// </summary>
    internal static bool IsPoll(string method, string? path)
    {
        if (path is null)
        {
            return false;
        }

        if (Matches(path, HealthPath) || Matches(path, AlivePath))
        {
            return true;
        }

        return HttpMethods.IsGet(method) && (Matches(path, "/status") || Matches(path, "/kv"));

        static bool Matches(string path, string segment) =>
            path.Equals(segment, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(segment + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Maps <c>/health</c> (every check) and <c>/alive</c> (only the liveness check).</summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapHealthChecks(HealthPath);
        app.MapHealthChecks(AlivePath, new HealthCheckOptions { Predicate = check => check.Tags.Contains(LiveTag) });
        return app;
    }
}
