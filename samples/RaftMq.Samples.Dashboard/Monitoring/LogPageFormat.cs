using System.Globalization;

namespace RaftMq.Samples.Dashboard.Monitoring;

/// <summary>Where an entry stands on the node that holds it.</summary>
internal enum LogEntryState
{
    /// <summary>In the node's log, but the node does not know it to be committed yet.</summary>
    Uncommitted,

    /// <summary>Committed, as far as the node knows, but not applied to its state machine yet.</summary>
    Committed,

    /// <summary>Committed and applied to the node's state machine.</summary>
    Applied,
}

/// <summary>How the log panel words a node's log entries, and which pages it reads next.</summary>
internal static class LogPageFormat
{
    /// <summary>The page sizes the panel offers.</summary>
    public static readonly IReadOnlyList<int> Limits = [25, 50, 100, 200];

    /// <summary>Where <paramref name="entry"/> stands on the node that sent <paramref name="page"/>.</summary>
    public static LogEntryState State(NodeLogReport page, LogEntryReport entry) =>
        entry.Index <= page.AppliedIndex ? LogEntryState.Applied
        : entry.Index <= page.CommitIndex ? LogEntryState.Committed
        : LogEntryState.Uncommitted;

    /// <summary>
    /// What the entry does, in a few words. <paramref name="name"/> turns a node id into the name the
    /// dashboard shows for it.
    /// </summary>
    public static string Describe(LogEntryReport entry, Func<string, string> name)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(name);
        return entry.Kind switch
        {
            "Command" => entry.Operation switch
            {
                "set" => $"set {entry.Key} = {entry.Value}{Cut(entry)}",
                "delete" => $"delete {entry.Key}{Cut(entry)}",
                _ => string.Create(CultureInfo.InvariantCulture, $"command ({entry.PayloadBytes} bytes)"),
            },
            "Configuration" when entry.Voters is { } voters => Configuration(voters, entry.Learners ?? [], entry.Tombstones ?? 0, name),
            "Configuration" => "configuration",
            "NoOp" => "no-op: a new leader's first entry in its term",
            "Session" => "client session housekeeping",
            "Dissolve" => "dissolve: this cluster gives way after a split bootstrap",
            _ => entry.Kind,
        };
    }

    /// <summary>
    /// The first index of the page before <paramref name="page"/>, or <see langword="null"/> when the
    /// page already starts right after the snapshot (or at index 1).
    /// </summary>
    public static long? OlderFrom(NodeLogReport page, int limit)
    {
        var first = page.Entries.Length > 0 ? page.Entries[0].Index : page.LastIndex + 1;
        var oldest = page.SnapshotIndex + 1;
        return first <= oldest ? null : Math.Max(oldest, first - limit);
    }

    /// <summary>
    /// The first index of the page after <paramref name="page"/>, or <see langword="null"/> when that
    /// page would reach the end of the log: the panel then follows the newest entries.
    /// </summary>
    public static long? NewerFrom(NodeLogReport page, int limit)
    {
        var next = page.Entries.Length > 0 ? page.Entries[^1].Index + 1 : page.SnapshotIndex + 1;
        return next + limit > page.LastIndex ? null : next;
    }

    private static string Cut(LogEntryReport entry) =>
        !entry.Truncated ? ""
        : entry.ValueBytes is { } bytes ? string.Create(CultureInfo.InvariantCulture, $" … ({bytes} bytes)")
        : " …";

    private static string Configuration(string[] voters, string[] learners, int tombstones, Func<string, string> name)
    {
        var text = "voters " + (voters.Length == 0 ? "none" : string.Join(", ", voters.Select(name)));
        if (learners.Length > 0)
        {
            text += " · learners " + string.Join(", ", learners.Select(name));
        }

        if (tombstones > 0)
        {
            text += string.Create(CultureInfo.InvariantCulture, $" · {tombstones} removed");
        }

        return text;
    }
}
