using System.Diagnostics;

namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>
/// Starts <c>dotnet RaftMq.Samples.Node.dll ...</c> as a child process with its output redirected. The
/// child inherits the dashboard's environment, so under Aspire it gets the OpenTelemetry exporter
/// settings (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c>, <c>OTEL_EXPORTER_OTLP_HEADERS</c>) as well.
/// </summary>
internal sealed class DotnetNodeProcessLauncher(DashboardSettings settings) : INodeProcessLauncher
{
    public INodeProcess Launch(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, Action<string> onOutput)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(onOutput);
        if (!File.Exists(settings.NodeAssembly))
        {
            throw new FileNotFoundException(
                $"The node assembly '{settings.NodeAssembly}' does not exist. Build the solution, or pass --node-assembly.",
                settings.NodeAssembly);
        }

        var info = new ProcessStartInfo(DotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(settings.NodeAssembly);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Forward(e.Data, onOutput);
        process.ErrorDataReceived += (_, e) => Forward(e.Data, onOutput);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new NodeProcess(process);
    }

    /// <summary>
    /// The <c>dotnet</c> host: the one <c>dotnet run</c> set in <c>DOTNET_HOST_PATH</c>, else the
    /// dashboard's own host when it runs as <c>dotnet RaftMq.Samples.Dashboard.dll</c>, else <c>dotnet</c>
    /// from the PATH.
    /// </summary>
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

    private static void Forward(string? line, Action<string> onOutput)
    {
        if (line is not null)
        {
            onOutput(line);
        }
    }

    private sealed class NodeProcess : INodeProcess
    {
        private readonly Process _process;

        public NodeProcess(Process process)
        {
            _process = process;
            Id = process.Id;
            Exited = WaitAsync(process);
        }

        public int Id { get; }

        public Task<int> Exited { get; }

        public void Kill()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It has already exited.
            }
        }

        public void Dispose() => _process.Dispose();

        private static async Task<int> WaitAsync(Process process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }
}
