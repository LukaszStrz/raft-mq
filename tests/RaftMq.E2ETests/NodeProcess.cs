using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;

namespace RaftMq.E2ETests;

/// <summary>
/// One sample node, <c>dotnet RaftMq.Samples.Node.dll</c>, as its own process with in-memory storage,
/// driven through its HTTP control endpoint like the dashboard does.
/// </summary>
internal sealed class NodeProcess : IAsyncDisposable
{
    private const int MaxOutputLines = 2000;

    private readonly Process _process;
    private readonly HttpClient _http;
    private readonly ConcurrentQueue<string> _output = new();

    private NodeProcess(string name, Process process, Uri controlUrl)
    {
        Name = name;
        _process = process;
        ControlUrl = controlUrl;
        _http = new HttpClient { BaseAddress = controlUrl, Timeout = TimeSpan.FromSeconds(10) };
        process.OutputDataReceived += (_, e) => Record(e.Data);
        process.ErrorDataReceived += (_, e) => Record(e.Data);
    }

    /// <summary>A short name for messages, such as <c>a1</c>.</summary>
    public string Name { get; }

    public Uri ControlUrl { get; }

    /// <summary>The node's id, once <see cref="WaitUntilRunningAsync"/> has read it.</summary>
    public string Id { get; private set; } = "";

    public bool HasExited => _process.HasExited;

    /// <summary>The last lines the node wrote, for failure messages.</summary>
    public string Output => string.Join(Environment.NewLine, _output);

    /// <summary>Starts a node of <paramref name="cluster"/> that bootstraps with three members.</summary>
    public static NodeProcess Start(string name, string cluster, string rabbitMq)
    {
        var port = FreePort();
        var info = new ProcessStartInfo(DotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "RaftMq.Samples.Node.dll"));
        foreach (var argument in new[]
        {
            "--cluster", cluster,
            "--rabbitmq", rabbitMq,
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--bootstrap", "3",

            // The node stops with the test run, even if the run crashes.
            "--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
        })
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["Logging__LogLevel__Default"] = "Information";

        // ASP.NET Core logs every request at Information, which would flood the output under load.
        info.Environment["Logging__LogLevel__Microsoft.AspNetCore"] = "Warning";
        var process = new Process { StartInfo = info };
        var node = new NodeProcess(name, process, new Uri($"http://127.0.0.1:{port}/"));
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return node;
    }

    /// <summary>Waits until the control endpoint answers, and reads the node's id.</summary>
    public async Task WaitUntilRunningAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException($"Node {Name} exited with code {_process.ExitCode}.{Environment.NewLine}{Output}");
            }

            if (await TryGetStatusAsync() is { } status)
            {
                Id = status.Id;
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Node {Name} did not answer within {timeout}.{Environment.NewLine}{Output}");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>The node's status, or <see langword="null"/> if it does not answer.</summary>
    public async Task<NodeStatus?> TryGetStatusAsync()
    {
        if (_process.HasExited)
        {
            return null;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await _http.GetAsync(new Uri("status", UriKind.Relative), cts.Token);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<NodeStatus>(cts.Token)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="key"/> through this node (a follower forwards it to the leader). Returns
    /// whether the node acknowledged the write: only then must it never be lost.
    /// </summary>
    public async Task<bool> TryPutAsync(string key, string value, CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent(value, Encoding.UTF8, "text/plain");
            using var response = await _http.PutAsync(new Uri($"kv/{Uri.EscapeDataString(key)}", UriKind.Relative), content, ct);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>Reads every key with a read barrier, or returns <see langword="null"/> if the node can't answer now.</summary>
    public async Task<Dictionary<string, string>?> TryGetItemsAsync()
    {
        try
        {
            using var response = await _http.GetAsync(new Uri("kv?consistent=true", UriKind.Relative));
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<Dictionary<string, string>>()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Asks the node to leave the cluster gracefully; it stops once it has left.</summary>
    public async Task LeaveAsync()
    {
        using var response = await _http.PostAsync(new Uri("leave", UriKind.Relative), content: null);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Waits until the process has exited.</summary>
    public async Task WaitForExitAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        await _process.WaitForExitAsync(cts.Token);
    }

    /// <summary>Kills the process at once, as a crash would.</summary>
    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
            // It has already exited.
        }
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        _process.Dispose();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private void Record(string? line)
    {
        if (line is null)
        {
            return;
        }

        _output.Enqueue(line);
        while (_output.Count > MaxOutputLines && _output.TryDequeue(out _))
        {
        }
    }

    /// <summary>The <c>dotnet</c> host that runs the tests, or <c>dotnet</c> from the PATH.</summary>
    private static string DotnetHost()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath && File.Exists(hostPath))
        {
            return hostPath;
        }

        var own = Environment.ProcessPath;
        return own is not null && Path.GetFileNameWithoutExtension(own).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? own
            : "dotnet";
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>The fields of the sample node's <c>GET /status</c> answer that the tests read.</summary>
internal sealed record NodeStatus(
    string Cluster,
    string Id,
    string Role,
    long Term,
    string? LeaderId,
    string[] Voters,
    string[] Learners,
    long CommitIndex,
    bool IsDegraded)
{
    public bool IsLeader => Role == "Leader";

    public bool IsMember(string id) => Voters.Contains(id) || Learners.Contains(id);
}
