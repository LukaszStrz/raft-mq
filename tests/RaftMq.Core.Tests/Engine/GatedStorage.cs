using System.Collections.Concurrent;
using System.Collections.Immutable;
using RaftMq.Storage;

namespace RaftMq.Tests.Engine;

/// <summary>
/// An <see cref="InMemoryStorage"/> whose writes of term, vote and log can be held back or failed,
/// and which can claim to be durable.
/// </summary>
internal sealed class GatedStorage : IRaftStorage
{
    private readonly InMemoryStorage _inner = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource _gate = Open();

    private readonly bool _keptOnDispose;

    /// <param name="isDurable">Whether the storage claims to be durable.</param>
    /// <param name="keptOnDispose">Whether the data survives disposal, so that a node can restart on it.</param>
    public GatedStorage(bool isDurable = false, bool keptOnDispose = false)
    {
        IsDurable = isDurable;
        _keptOnDispose = keptOnDispose;
    }

    public bool IsDurable { get; }

    /// <summary>Gets or sets an exception that every later term, vote or log write throws.</summary>
    public Exception? FailWith { get; set; }

    /// <summary>Gets how many term, vote and log writes completed.</summary>
    public int CompletedWrites => Volatile.Read(ref _completedWrites);

    private int _completedWrites;

    /// <summary>Gets the completed term, vote and log writes in order, such as <c>append 2-4</c>.</summary>
    public ConcurrentQueue<string> Operations { get; } = [];

    /// <summary>Gets how many writes wait for <see cref="Release"/> or <see cref="ReleaseOne"/>.</summary>
    public int WaitingWrites => Volatile.Read(ref _waitingWrites);

    private int _waitingWrites;

    /// <summary>Holds back term, vote and log writes until <see cref="Release"/>.</summary>
    public void Block()
    {
        lock (_lock)
        {
            if (_gate.Task.IsCompleted)
            {
                _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    /// <summary>Lets held and later writes through.</summary>
    public void Release()
    {
        lock (_lock)
        {
            _gate.TrySetResult();
        }
    }

    /// <summary>Lets the writes that wait now through and holds back later ones.</summary>
    public void ReleaseOne()
    {
        lock (_lock)
        {
            _gate.TrySetResult();
            _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public ValueTask<RaftStorageState> LoadAsync(CancellationToken cancellationToken = default) => _inner.LoadAsync(cancellationToken);

    public async ValueTask SaveTermAndVoteAsync(long term, NodeId? votedFor, CancellationToken cancellationToken = default)
    {
        await PassGateAsync(cancellationToken);
        await _inner.SaveTermAndVoteAsync(term, votedFor, cancellationToken);
        Complete($"term {term}");
    }

    public async ValueTask AppendAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default)
    {
        await PassGateAsync(cancellationToken);
        await _inner.AppendAsync(entries, cancellationToken);
        Complete($"append {entries[0].Index}-{entries[^1].Index}");
    }

    public async ValueTask TruncateFromAsync(long index, CancellationToken cancellationToken = default)
    {
        await PassGateAsync(cancellationToken);
        await _inner.TruncateFromAsync(index, cancellationToken);
        Complete($"truncate {index}");
    }

    public ValueTask<IReadOnlyList<LogEntry>> ReadAsync(long fromIndex, int maxCount, CancellationToken cancellationToken = default) =>
        _inner.ReadAsync(fromIndex, maxCount, cancellationToken);

    public ValueTask SaveSnapshotAsync(SnapshotMetadata metadata, Stream data, CancellationToken cancellationToken = default) =>
        _inner.SaveSnapshotAsync(metadata, data, cancellationToken);

    public ValueTask<Stream?> OpenSnapshotAsync(CancellationToken cancellationToken = default) => _inner.OpenSnapshotAsync(cancellationToken);

    public ValueTask SaveConfigurationAsync(PersistedConfiguration configuration, CancellationToken cancellationToken = default) =>
        _inner.SaveConfigurationAsync(configuration, cancellationToken);

    public ValueTask SaveBootstrapLockAsync(ImmutableSortedSet<NodeId> lockedSet, CancellationToken cancellationToken = default) =>
        _inner.SaveBootstrapLockAsync(lockedSet, cancellationToken);

    public ValueTask WipeAsync(CancellationToken cancellationToken = default) => _inner.WipeAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        Release();
        return _keptOnDispose ? ValueTask.CompletedTask : _inner.DisposeAsync();
    }

    private static TaskCompletionSource Open()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        return gate;
    }

    private void Complete(string operation)
    {
        Operations.Enqueue(operation);
        Interlocked.Increment(ref _completedWrites);
    }

    private async Task PassGateAsync(CancellationToken cancellationToken)
    {
        Task gate;
        lock (_lock)
        {
            gate = _gate.Task;
        }

        Interlocked.Increment(ref _waitingWrites);
        try
        {
            await gate.WaitAsync(cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _waitingWrites);
        }

        if (FailWith is { } error)
        {
            throw error;
        }
    }
}
