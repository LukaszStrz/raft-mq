using RaftMq.Samples.Dashboard;
using RaftMq.Samples.Dashboard.Components;
using RaftMq.Samples.Dashboard.Processes;

// The sample dashboard: starts, stops, kills and pauses node processes of RaftMq.Samples.Node.
// See samples/README.md for the command-line options.
var builder = WebApplication.CreateBuilder(args);
var settings = DashboardSettings.From(builder.Configuration);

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

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
}

app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

await app.RunAsync();
