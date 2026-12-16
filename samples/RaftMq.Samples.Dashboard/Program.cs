using RaftMq.Discovery;
using RaftMq.Samples.Dashboard;
using RaftMq.Samples.Dashboard.Components;
using RaftMq.Samples.Dashboard.Monitoring;
using RaftMq.Samples.Dashboard.Processes;
using RaftMq.Transport.RabbitMQ;

// The sample dashboard: starts, stops, kills and pauses node processes of RaftMq.Samples.Node, and
// shows the cluster live.
// See samples/README.md for the command-line options.
var builder = WebApplication.CreateBuilder(args);
var settings = DashboardSettings.From(builder.Configuration);

// OpenTelemetry and health checks; telemetry is exported only under Aspire (or another OTLP endpoint).
builder.AddServiceDefaults();

// Against DNS rebinding: only local Host headers (and a codespace's forwarded ports), unless
// --AllowedHosts says otherwise.
builder.UseDefaultAllowedHosts(DashboardSettings.LocalHosts);

// Serve the Blazor script and CSS from the build output in every environment, not only Development,
// so `dotnet RaftMq.Samples.Dashboard.dll` works as well as `dotnet run`.
builder.WebHost.UseStaticWebAssets();

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<INodeProcessLauncher, DotnetNodeProcessLauncher>();
builder.Services.AddHttpClient<INodeControlClient, HttpNodeControlClient>(http => http.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton(provider => new NodeProcessManager(
    provider.GetRequiredService<DashboardSettings>(),
    provider.GetRequiredService<INodeProcessLauncher>(),
    provider.GetRequiredService<INodeControlClient>(),
    provider.GetRequiredService<TimeProvider>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<NodeProcessManager>());

// The live view: a passive observer on the cluster's control channel, plus status polls.
builder.Services.AddSingleton(provider => new ClusterMonitor(
    provider.GetRequiredService<DashboardSettings>(),
    provider.GetRequiredService<NodeProcessManager>(),
    provider.GetRequiredService<INodeControlClient>(),
    ct => DiscoveryObserver.StartAsync(
        settings.Cluster,
        new RabbitMqTransport(
            new RabbitMqTransportOptions { ConnectionString = settings.ObserverConnectionString },
            provider.GetRequiredService<ILogger<RabbitMqTransport>>()),
        provider.GetRequiredService<TimeProvider>(),
        provider.GetRequiredService<ILoggerFactory>(),
        ct),
    provider.GetRequiredService<TimeProvider>(),
    provider.GetRequiredService<ILogger<ClusterMonitor>>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<ClusterMonitor>());

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
}

app.MapDefaultEndpoints();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

await app.RunAsync();
