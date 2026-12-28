using System.Collections.Immutable;
using System.Threading.Channels;
using RaftMq.Storage;

namespace RaftMq.Engine;

/// <summary>
/// One write the node loop hands to the <see cref="StorageWriter"/>: the term and vote, then the
/// log change, of one <see cref="StepResult"/>.
/// </summary>
/// <param name="Sequence">The write's number. Writes complete in this order.</param>
/// <param name="TermAndVote">The term and vote to store, or <see langword="null"/>.</param>
/// <param name="Log">The log change to store, or <see langword="null"/>.</param>
/// <param name="Snapshot">A snapshot received from the leader, stored before <paramref name="Log"/>, or <see langword="null"/>.</param>
/// <param name="BootstrapLock">The bootstrap set the node locks, or <see langword="null"/>.</param>
/// <param name="Configuration">The first configuration the node committed or joined, with its incarnation, or <see langword="null"/>.</param>
internal sealed record StorageWrite(
    long Sequence,
    TermAndVote? TermAndVote,
    LogWrite? Log,
    SnapshotInstall? Snapshot = null,
    ImmutableSortedSet<NodeId>? BootstrapLock = null,
    PersistedConfiguration? Configuration = null);

/// <summary>
/// Writes to <see cref="IRaftStorage"/> off the node loop, one write at a time and in order, so
/// the loop keeps handling timers and messages while the disk is slow.
/// </summary>
/// <remarks>
/// Writes that only append entries and queue up behind a slow one are stored with one
/// <see cref="IRaftStorage.AppendAsync"/>, up to <see cref="MaxGroupBytes"/>, so that they share one
/// disk flush. Every other write is stored on its own, in its place in the order.
/// <para>
/// After each write the writer calls the completion callback with the write and
/// <see langword="null"/>, or with the exception that failed it. It stops at the first failure:
/// later writes depend on the earlier ones, so it never skips one. If a joined append fails, only
/// its first write is reported, as failed; none of its writes is reported as stored.
/// </para>
/// </remarks>
internal sealed class StorageWriter : IAsyncDisposable
{
    /// <summary>
    /// The most bytes of entries, by <see cref="LogEntrySize"/>, that joined writes may hold
    /// together. It bounds how long the first of them waits for the others to be written. A single
    /// write over the limit is stored on its own.
    /// </summary>
    internal const long MaxGroupBytes = 4 * 1024 * 1024;

    private readonly IRaftStorage _storage;
    private readonly SnapshotStore? _snapshots;
    private readonly Action<StorageWrite, Exception?> _completed;
    private readonly Channel<StorageWrite> _queue = Channel.CreateUnbounded<StorageWrite>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _run;
    private int _disposed;

    /// <summary>
    /// Creates the writer and starts its loop.
    /// </summary>
    /// <param name="storage">The storage to write to.</param>
    /// <param name="completed">Called after each write, with the exception if it failed. It must not throw.</param>
    /// <param name="snapshots">Stores snapshots received from the leader; required for writes that carry one.</param>
    public StorageWriter(IRaftStorage storage, Action<StorageWrite, Exception?> completed, SnapshotStore? snapshots = null)
    {
        _snapshots = snapshots;
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(completed);
        _storage = storage;
        _completed = completed;
        _run = Task.Run(RunAsync);
    }

    /// <summary>
    /// Queues a write. It is dropped if the writer has stopped.
    /// </summary>
    public void Enqueue(StorageWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        _queue.Writer.TryWrite(write);
    }

    /// <summary>
    /// Stops the writer: cancels the write in progress and drops the queued ones. A second call
    /// waits for the writer to stop.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _run.ConfigureAwait(false);
            return;
        }

        _queue.Writer.TryComplete();
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _run.ConfigureAwait(false);
        _stopping.Dispose();
    }

    private async Task RunAsync()
    {
        var ct = _stopping.Token;
        var group = new List<StorageWrite>();
        try
        {
            await foreach (var write in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                group.Clear();
                group.Add(write);
                TakeQueuedAppends(group);
                try
                {
                    await WriteAsync(Join(group), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _queue.Writer.TryComplete();
                    _completed(write, ex);
                    return;
                }

                foreach (var stored in group)
                {
                    _completed(stored, null);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// Adds the queued writes that can be stored together with the one in <paramref name="group"/>,
    /// up to the first that cannot.
    /// </summary>
    private void TakeQueuedAppends(List<StorageWrite> group)
    {
        if (!IsPlainAppend(group[0]))
        {
            return;
        }

        var bytes = SizeOf(group[0]);
        while (_queue.Reader.TryPeek(out var next) && IsPlainAppend(next))
        {
            bytes += SizeOf(next);
            if (bytes > MaxGroupBytes || !_queue.Reader.TryRead(out next))
            {
                return;
            }

            group.Add(next);
        }
    }

    /// <summary>
    /// Whether a write does nothing but append entries.
    /// </summary>
    private static bool IsPlainAppend(StorageWrite write) => write is
    {
        TermAndVote: null,
        Log.TruncateFrom: null,
        Snapshot: null,
        BootstrapLock: null,
        Configuration: null,
    };

    private static long SizeOf(StorageWrite append)
    {
        var bytes = 0L;
        foreach (var entry in append.Log!.Entries)
        {
            bytes += LogEntrySize.Estimate(entry);
        }

        return bytes;
    }

    private static StorageWrite Join(List<StorageWrite> group) => group.Count == 1
        ? group[0]
        : group[^1] with { Log = new LogWrite(null, [.. group.SelectMany(w => w.Log!.Entries)]) };

    private async ValueTask WriteAsync(StorageWrite write, CancellationToken ct)
    {
        if (write.BootstrapLock is { } locked)
        {
            await _storage.SaveBootstrapLockAsync(locked, ct).ConfigureAwait(false);
        }

        if (write.Configuration is { } configuration)
        {
            await _storage.SaveConfigurationAsync(configuration, ct).ConfigureAwait(false);
        }

        // Term and vote first: a log write in the same step may hold entries of the new term.
        if (write.TermAndVote is { } termAndVote)
        {
            await _storage.SaveTermAndVoteAsync(termAndVote.Term, termAndVote.VotedFor, ct).ConfigureAwait(false);
        }

        if (write.Snapshot is { } snapshot)
        {
            // The applier may have stored a snapshot as recent meanwhile; then this one is not needed.
            var store = _snapshots ?? throw new InvalidOperationException("The writer has no snapshot store.");
            using var data = SnapshotFormat.OpenRead(snapshot.Data);
            await store.SaveAsync(snapshot.Metadata, data, ct).ConfigureAwait(false);
        }

        if (write.Log is { } log)
        {
            if (log.TruncateFrom is { } index)
            {
                await _storage.TruncateFromAsync(index, ct).ConfigureAwait(false);
            }

            if (!log.Entries.IsEmpty)
            {
                await _storage.AppendAsync(log.Entries, ct).ConfigureAwait(false);
            }
        }
    }
}
