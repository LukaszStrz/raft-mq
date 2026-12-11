namespace RaftMq.Samples.Dashboard.Processes;

/// <summary>Starts node processes. The real one runs <c>dotnet RaftMq.Samples.Node.dll</c>; tests use a fake.</summary>
internal interface INodeProcessLauncher
{
    /// <summary>
    /// Starts a node process with <paramref name="arguments"/>, and with <paramref name="environment"/>
    /// set on top of the dashboard's own environment variables. Each line it writes to standard output
    /// or standard error is passed to <paramref name="onOutput"/>, from any thread.
    /// </summary>
    INodeProcess Launch(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, Action<string> onOutput);
}

/// <summary>A running (or exited) node process.</summary>
internal interface INodeProcess : IDisposable
{
    int Id { get; }

    /// <summary>Completes with the exit code once the process has exited.</summary>
    Task<int> Exited { get; }

    /// <summary>Kills the process at once, as a crash would. Does nothing once it has exited.</summary>
    void Kill();
}
