using System.Collections.Immutable;

namespace RaftMq.Engine;

/// <summary>
/// The in-memory copy of a node's log after its last snapshot. The state machine reads and changes
/// it synchronously; the node loop mirrors every change to storage.
/// </summary>
/// <remarks>
/// Index 0 is the empty start of the log, with term 0. After a snapshot the log starts just past
/// the snapshot's last included entry, whose index and term are kept as the log's base.
/// </remarks>
internal sealed class RaftLog
{
    private readonly List<LogEntry> _entries = [];

    /// <summary>
    /// Creates a log from the entries loaded from storage.
    /// </summary>
    /// <param name="baseIndex">The index of the snapshot's last included entry, or 0 without a snapshot.</param>
    /// <param name="baseTerm">The term of that entry, or 0 without a snapshot.</param>
    /// <param name="entries">The entries after <paramref name="baseIndex"/>, in index order.</param>
    /// <exception cref="ArgumentException">The entries do not follow the base without gaps, or their terms go down.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The base is negative, or only one of index and term is 0.</exception>
    public RaftLog(long baseIndex, long baseTerm, IEnumerable<LogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegative(baseIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(baseTerm);
        if ((baseIndex == 0) != (baseTerm == 0))
        {
            throw new ArgumentOutOfRangeException(nameof(baseTerm), baseTerm, "The base term is 0 exactly when the base index is.");
        }

        BaseIndex = baseIndex;
        BaseTerm = baseTerm;
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(entries));
            if (!CanAppend(entry))
            {
                throw new ArgumentException($"Entry {entry} does not follow index {LastIndex}, term {LastTerm}.", nameof(entries));
            }

            _entries.Add(entry);
        }
    }

    /// <summary>
    /// Gets the index of the last entry covered by the snapshot, or 0.
    /// </summary>
    public long BaseIndex { get; private set; }

    /// <summary>
    /// Gets the term of the last entry covered by the snapshot, or 0.
    /// </summary>
    public long BaseTerm { get; private set; }

    /// <summary>
    /// Gets the index of the first entry held in memory. Larger than <see cref="LastIndex"/> when the
    /// log holds no entries.
    /// </summary>
    public long FirstIndex => BaseIndex + 1;

    /// <summary>
    /// Gets the index of the last entry, or the base index when the log holds no entries.
    /// </summary>
    public long LastIndex => BaseIndex + _entries.Count;

    /// <summary>
    /// Gets the term of the last entry, or the base term when the log holds no entries.
    /// </summary>
    public long LastTerm => _entries.Count == 0 ? BaseTerm : _entries[^1].Term;

    /// <summary>
    /// Gets the timestamp of the last entry held in memory, or <see langword="null"/> if there is none.
    /// </summary>
    public DateTimeOffset? LastTimestamp => _entries.Count == 0 ? null : _entries[^1].Timestamp;

    /// <summary>
    /// Gets the term of the entry at <paramref name="index"/>: 0 for index 0, the base term for the
    /// base index, or <see langword="null"/> if the index is compacted or past the end.
    /// </summary>
    public long? TermAt(long index)
    {
        if (index == BaseIndex)
        {
            return BaseTerm;
        }

        return index > BaseIndex && index <= LastIndex ? _entries[(int)(index - FirstIndex)].Term : null;
    }

    /// <summary>
    /// Gets the entry at <paramref name="index"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The log does not hold that entry.</exception>
    public LogEntry this[long index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(index, FirstIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(index, LastIndex);
            return _entries[(int)(index - FirstIndex)];
        }
    }

    /// <summary>
    /// Gets the entries from <paramref name="fromIndex"/> on, stopping before their estimated wire
    /// size would pass <paramref name="maxBytes"/>. The first entry is always included, even when it
    /// alone is larger, so replication cannot stall on it.
    /// </summary>
    /// <param name="fromIndex">The first index, at least <see cref="FirstIndex"/>.</param>
    /// <param name="maxBytes">The limit on the sum of <see cref="LogEntrySize.Estimate"/>.</param>
    /// <returns>The entries, or an empty array if <paramref name="fromIndex"/> is past the end.</returns>
    public ImmutableArray<LogEntry> Slice(long fromIndex, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fromIndex, FirstIndex);
        var builder = ImmutableArray.CreateBuilder<LogEntry>();
        long total = 0;
        for (var index = fromIndex; index <= LastIndex; index++)
        {
            var entry = this[index];
            total += LogEntrySize.Estimate(entry);
            if (builder.Count > 0 && total > maxBytes)
            {
                break;
            }

            builder.Add(entry);
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Gets the index of the first entry of the run of entries with the same term that ends at
    /// <paramref name="index"/>, but no lower than <see cref="FirstIndex"/>.
    /// </summary>
    public long FirstIndexOfTermAt(long index)
    {
        var term = TermAt(index) ?? throw new ArgumentOutOfRangeException(nameof(index));
        while (index > FirstIndex && TermAt(index - 1) == term)
        {
            index--;
        }

        return index;
    }

    /// <summary>
    /// Gets the index of the last entry with <paramref name="term"/>, or <see langword="null"/> if
    /// the log holds none (the base counts).
    /// </summary>
    public long? LastIndexOfTerm(long term)
    {
        for (var index = LastIndex; index >= BaseIndex; index--)
        {
            var at = TermAt(index);
            if (at == term)
            {
                return index;
            }

            if (at < term)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Appends an entry.
    /// </summary>
    /// <exception cref="ArgumentException">The entry does not follow the last one, or its term is lower.</exception>
    public void Append(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!CanAppend(entry))
        {
            throw new ArgumentException($"Entry {entry} does not follow index {LastIndex}, term {LastTerm}.", nameof(entry));
        }

        _entries.Add(entry);
    }

    /// <summary>
    /// Removes the entry at <paramref name="index"/> and every entry after it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is not held in memory.</exception>
    public void TruncateFrom(long index)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, FirstIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, LastIndex);
        _entries.RemoveRange((int)(index - FirstIndex), (int)(LastIndex - index + 1));
    }

    /// <summary>
    /// Drops the entries up to <paramref name="index"/>, which a snapshot now covers, and keeps the
    /// rest. The entry at <paramref name="index"/> becomes the base.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is below the base or past the end.</exception>
    public void CompactTo(long index)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, BaseIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, LastIndex);
        var term = TermAt(index)!.Value;
        _entries.RemoveRange(0, (int)(index - BaseIndex));
        BaseIndex = index;
        BaseTerm = term;
    }

    /// <summary>
    /// Drops every entry and starts the log after a snapshot that ends at <paramref name="index"/>
    /// in <paramref name="term"/>, as a follower does when a snapshot replaces a log that does not
    /// hold that entry.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The index or term is less than 1.</exception>
    public void ResetTo(long index, long term)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(term, 1);
        _entries.Clear();
        BaseIndex = index;
        BaseTerm = term;
    }

    private bool CanAppend(LogEntry entry) => entry.Index == LastIndex + 1 && entry.Term >= LastTerm;
}
