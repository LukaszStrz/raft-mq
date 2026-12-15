using System.Buffers.Binary;
using System.Text;

namespace RaftMq.Samples.Node;

/// <summary>
/// <c>GET /log</c>: a read-only page of this node's own Raft log, for the dashboard's log panel.
/// Like the rest of the control endpoint it listens on 127.0.0.1 only.
/// </summary>
/// <remarks>
/// <c>?limit=</c> is the number of entries (default <see cref="DefaultLimit"/>, at most
/// <see cref="MaxLimit"/>), and <c>?from=</c> the first index; without it the page holds the newest
/// entries. Keys and values longer than <see cref="MaxShownChars"/> characters are cut, so a page
/// stays small whatever was written.
/// </remarks>
internal static class LogEndpoint
{
    /// <summary>The number of entries a page holds when the request does not say.</summary>
    public const int DefaultLimit = 50;

    /// <summary>The most entries one page holds: the read runs on the node's event loop.</summary>
    public const int MaxLimit = 200;

    /// <summary>The most characters of a key or value a page shows.</summary>
    public const int MaxShownChars = 256;

    private const byte SetOperation = 1;
    private const byte DeleteOperation = 2;

    public static async Task<IResult> GetLogAsync(IRaftNode node, long? from, int? limit, CancellationToken ct)
    {
        var count = limit ?? DefaultLimit;
        if (count < 1 || from < 1)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "from and limit must be 1 or more.");
        }

        count = Math.Min(count, MaxLimit);
        try
        {
            var start = from ?? Math.Max(1, node.GetStatus().LastLogIndex - count + 1);
            var page = await node.ReadLogAsync(start, count, ct).ConfigureAwait(false);
            return Results.Ok(Describe(node.Id, page, node.GetStatus().AppliedIndex));
        }
        catch (InvalidOperationException ex)
        {
            // The node is not started yet, or it stopped (ObjectDisposedException included).
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: ex.GetType().Name, detail: ex.Message);
        }
    }

    /// <summary>Turns a page of the node's log into the JSON answer.</summary>
    internal static LogResponse Describe(NodeId id, RaftLogPage page, long appliedIndex) => new(
        Id: id.ToString(),
        SnapshotIndex: page.SnapshotIndex,
        SnapshotTerm: page.SnapshotTerm,
        LastIndex: page.LastIndex,
        CommitIndex: page.CommitIndex,
        AppliedIndex: appliedIndex,
        Entries: [.. page.Entries.Select(Describe)]);

    private static LogEntryResponse Describe(RaftLogPageEntry item)
    {
        var entry = item.Entry;
        var response = new LogEntryResponse(
            Index: entry.Index,
            Term: entry.Term,
            Kind: entry.Kind.ToString(),
            Timestamp: entry.Timestamp,
            PayloadBytes: entry.Payload.Length);
        return entry.Kind switch
        {
            LogEntryKind.Command => DescribeCommand(response, item),
            LogEntryKind.Configuration when item.Configuration is { } configuration => response with
            {
                Voters = [.. configuration.Voters.Select(static node => node.ToString())],
                Learners = [.. configuration.Learners.Select(static node => node.ToString())],
                Tombstones = configuration.Tombstones.Count,
            },
            _ => response,
        };
    }

    /// <summary>
    /// Reads a <see cref="KeyValueStateMachine"/> command: an operation byte, the key's length
    /// (32-bit little-endian), the key in UTF-8, then the value of a set.
    /// </summary>
    private static LogEntryResponse DescribeCommand(LogEntryResponse response, RaftLogPageEntry item)
    {
        response = response with { Proposal = item.ProposalId?.ToString() };
        var command = item.Entry.Payload.Span;
        if (command.Length < 5 || command[0] is not (SetOperation or DeleteOperation))
        {
            return response with { Operation = "unknown" };
        }

        var keyLength = BinaryPrimitives.ReadInt32LittleEndian(command[1..]);
        if (keyLength < 0 || keyLength > command.Length - 5)
        {
            return response with { Operation = "unknown" };
        }

        var (key, keyCut) = Shorten(command.Slice(5, keyLength));
        var value = command[(5 + keyLength)..];
        if (command[0] == DeleteOperation)
        {
            return response with { Operation = "delete", Key = key, Truncated = keyCut };
        }

        var (shown, valueCut) = Shorten(value);
        return response with
        {
            Operation = "set",
            Key = key,
            Value = shown,
            ValueBytes = value.Length,
            Truncated = keyCut || valueCut,
        };
    }

    /// <summary>Decodes UTF-8 text and cuts it to <see cref="MaxShownChars"/> characters, never inside a surrogate pair.</summary>
    internal static (string Text, bool Cut) Shorten(ReadOnlySpan<byte> utf8)
    {
        // A character takes at most 4 bytes, so decoding a bounded prefix is enough.
        var prefix = utf8.Length > MaxShownChars * 4 ? utf8[..(MaxShownChars * 4)] : utf8;
        var text = Encoding.UTF8.GetString(prefix);
        var cut = prefix.Length < utf8.Length;
        if (text.Length > MaxShownChars)
        {
            var length = char.IsHighSurrogate(text[MaxShownChars - 1]) ? MaxShownChars - 1 : MaxShownChars;
            return (text[..length], true);
        }

        return (text, cut);
    }
}

/// <summary>A page of a node's Raft log, oldest entry first.</summary>
internal sealed record LogResponse(
    string Id,
    long SnapshotIndex,
    long SnapshotTerm,
    long LastIndex,
    long CommitIndex,
    long AppliedIndex,
    LogEntryResponse[] Entries);

/// <summary>
/// One log entry. A key/value command fills <see cref="Operation"/>, <see cref="Key"/> and, for a
/// set, <see cref="Value"/>; a configuration entry fills <see cref="Voters"/>, <see cref="Learners"/>
/// and the number of <see cref="Tombstones"/> (removed ids that may never return).
/// </summary>
internal sealed record LogEntryResponse(long Index, long Term, string Kind, DateTimeOffset Timestamp, int PayloadBytes)
{
    public string? Proposal { get; init; }

    public string? Operation { get; init; }

    public string? Key { get; init; }

    public string? Value { get; init; }

    public int? ValueBytes { get; init; }

    public bool Truncated { get; init; }

    public string[]? Voters { get; init; }

    public string[]? Learners { get; init; }

    public int? Tombstones { get; init; }
}
