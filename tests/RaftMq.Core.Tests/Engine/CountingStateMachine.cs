using System.Collections.Concurrent;
using System.Text;

namespace RaftMq.Tests.Engine;

/// <summary>
/// Records every command it applies, answers "command#n" where n counts the applies of that
/// command, and throws <see cref="FormatException"/> for "fail".
/// </summary>
internal sealed class CountingStateMachine : IStateMachine
{
    private readonly ConcurrentQueue<string> _applied = new();

    public IReadOnlyList<string> Applied => [.. _applied];

    public ValueTask<ReadOnlyMemory<byte>> ApplyAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        var command = Encoding.UTF8.GetString(entry.Payload.Span);
        _applied.Enqueue(command);
        if (command == "fail")
        {
            throw new FormatException("fail");
        }

        var count = _applied.Count(c => c == command);
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encoding.UTF8.GetBytes($"{command}#{count}"));
    }

    public ValueTask CreateSnapshotAsync(Stream destination, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask RestoreSnapshotAsync(Stream source, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
