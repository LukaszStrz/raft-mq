using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using RaftMq.Messages;

namespace RaftMq.Serialization;

/// <summary>
/// The receiving side's gate for raw payloads: it drops a message from another protocol version
/// (D-10), from another cluster, or that is malformed, and passes on the rest as an
/// <see cref="Envelope"/>.
/// </summary>
/// <remarks>
/// <para>
/// The header is checked before the body is read, because a body from another protocol version
/// may not parse. Each kind of drop is logged once per sender as a warning, and repeats at debug
/// level, so one misconfigured node does not flood the log. To keep memory bounded, the filter
/// forgets which senders it has warned about once it has seen about <see cref="MaxRememberedSenders"/>
/// of them (concurrent callers make the bound approximate), and then warns again.
/// </para>
/// <para>
/// This bounds memory, not log volume against a hostile publisher: the sender id is not
/// authenticated, so a client that can publish to the broker can forge a new id per message and
/// get a warning for each. Broker authentication and ACLs (D-6) are what keep such clients out.
/// </para>
/// <para>The filter is thread-safe: transports call it from any thread.</para>
/// </remarks>
internal sealed partial class InboundEnvelopeFilter
{
    /// <summary>The number of (reason, sender) pairs remembered before the memory is cleared.</summary>
    internal const int MaxRememberedSenders = 1024;

    /// <summary>The most warnings the filter writes in a minute, across all senders and reasons.</summary>
    internal const int MaxWarningsPerMinute = 10;

    /// <summary>The most characters of a sender's cluster name a log message shows.</summary>
    internal const int MaxLoggedNameLength = 128;

    /// <summary>The most characters of a read error a log message shows. The error can quote the payload.</summary>
    internal const int MaxLoggedErrorLength = 512;

    private static readonly TimeSpan WarningWindow = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(DropReason Reason, NodeId Sender), byte> warned = new();
    private readonly string clusterName;
    private readonly ProtocolVersion version;
    private readonly IMessageSerializer serializer;
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly Lock windowLock = new();
    private long windowStart;
    private int warningsInWindow;

    /// <summary>
    /// Creates a filter.
    /// </summary>
    /// <param name="clusterName">The local cluster's name.</param>
    /// <param name="version">The local protocol version, normally <see cref="ProtocolVersion.Current"/>.</param>
    /// <param name="serializer">Reads the payloads.</param>
    /// <param name="logger">Receives a warning per kind of drop and sender.</param>
    /// <param name="time">The clock for the warning rate limit, or <see langword="null"/> for the system clock.</param>
    public InboundEnvelopeFilter(string clusterName, ProtocolVersion version, IMessageSerializer serializer, ILogger logger, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(clusterName);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(logger);
        this.clusterName = clusterName;
        this.version = version;
        this.serializer = serializer;
        this.logger = logger;
        this.time = time ?? TimeProvider.System;
        windowStart = this.time.GetTimestamp();
    }

    /// <summary>
    /// Why a message was dropped.
    /// </summary>
    internal enum DropReason
    {
        /// <summary>The payload could not be read.</summary>
        Malformed,

        /// <summary>The sender runs another protocol version.</summary>
        VersionMismatch,

        /// <summary>The sender belongs to another cluster.</summary>
        ForeignCluster,
    }

    /// <summary>
    /// Reads a payload and decides whether the engine should see it.
    /// </summary>
    /// <param name="payload">The payload a transport received.</param>
    /// <param name="envelope">The envelope, if the message is accepted.</param>
    /// <returns><see langword="true"/> if the message is accepted; <see langword="false"/> if it was dropped.</returns>
    public bool TryAccept(ReadOnlyMemory<byte> payload, [NotNullWhen(true)] out Envelope? envelope) =>
        TryAccept(payload, out envelope, out _);

    /// <summary>
    /// Reads a payload and decides whether the engine should see it, and says why not.
    /// </summary>
    /// <param name="payload">The payload a transport received.</param>
    /// <param name="envelope">The envelope, if the message is accepted.</param>
    /// <param name="reason">Why the message was dropped, if it was.</param>
    /// <returns><see langword="true"/> if the message is accepted; <see langword="false"/> if it was dropped.</returns>
    public bool TryAccept(ReadOnlyMemory<byte> payload, [NotNullWhen(true)] out Envelope? envelope, out DropReason reason)
    {
        envelope = null;
        reason = DropReason.Malformed;

        EnvelopeHeader header;
        try
        {
            header = serializer.ReadHeader(payload);
        }
        catch (FormatException ex)
        {
            var level = Level(DropReason.Malformed, default);
            var error = Loggable(ex);
            LogUnreadable(logger, level, error);
            return false;
        }

        if (header.Version != version)
        {
            reason = DropReason.VersionMismatch;
            var level = Level(DropReason.VersionMismatch, header.From);
            LogVersionMismatch(logger, level, header.From, header.Version, version);
            return false;
        }

        if (!string.Equals(header.Cluster, clusterName, StringComparison.Ordinal))
        {
            reason = DropReason.ForeignCluster;
            var level = Level(DropReason.ForeignCluster, header.From);
            var senderCluster = Printable(header.Cluster, MaxLoggedNameLength);
            LogForeignCluster(logger, level, header.From, senderCluster, clusterName);
            return false;
        }

        try
        {
            envelope = serializer.Deserialize(payload);
            return true;
        }
        catch (FormatException ex)
        {
            var level = Level(DropReason.Malformed, header.From);
            var error = Loggable(ex);
            LogMalformed(logger, level, header.From, error);
            return false;
        }
    }

    /// <summary>
    /// Warns for the first drop of each (reason, sender) pair while the global limit allows it.
    /// A pair is remembered only once it was warned about, so a warning the limit held back comes
    /// with that sender's next drop after the window.
    /// </summary>
    private LogLevel Level(DropReason reason, NodeId sender) =>
        !warned.ContainsKey((reason, sender)) && TakeWarning() && ShouldWarn(reason, sender) ? LogLevel.Warning : LogLevel.Debug;

    /// <summary>
    /// Counts a warning against the global limit, and returns whether it may be written.
    /// </summary>
    private bool TakeWarning()
    {
        lock (windowLock)
        {
            if (time.GetElapsedTime(windowStart) >= WarningWindow)
            {
                windowStart = time.GetTimestamp();
                warningsInWindow = 0;
            }

            return ++warningsInWindow <= MaxWarningsPerMinute;
        }
    }

    /// <summary>
    /// The error as it is logged: only its message, made safe. The original can quote the payload, such
    /// as a metadata key in a JSON path, in its own message and in every inner exception's.
    /// </summary>
    private static FormatException Loggable(FormatException error) => new(Printable(error.Message, MaxLoggedErrorLength));

    /// <summary>
    /// Makes text a sender controls safe to log: cut to <paramref name="maxLength"/> characters, with
    /// control and format characters and line separators replaced, so it can't forge or flood log lines.
    /// </summary>
    private static string Printable(string text, int maxLength)
    {
        var shown = text.Length > maxLength ? string.Concat(text.AsSpan(0, maxLength), "…") : text;
        return string.Create(shown.Length, shown, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = char.GetUnicodeCategory(source[i]) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    ? '?'
                    : source[i];
            }
        });
    }

    private bool ShouldWarn(DropReason reason, NodeId sender)
    {
        if (warned.ContainsKey((reason, sender)))
        {
            return false;
        }

        if (warned.Count >= MaxRememberedSenders)
        {
            warned.Clear();
        }

        return warned.TryAdd((reason, sender), 0);
    }

    [LoggerMessage(
        EventId = 1001,
        Message = "Dropped a message from {Sender}: it uses protocol version {SenderVersion}, but this node uses {LocalVersion}. All nodes of a cluster must run the same protocol version.")]
    private static partial void LogVersionMismatch(ILogger logger, LogLevel level, NodeId sender, ProtocolVersion senderVersion, ProtocolVersion localVersion);

    [LoggerMessage(
        EventId = 1002,
        Message = "Dropped a message from {Sender}: it belongs to cluster '{SenderCluster}', but this node belongs to '{LocalCluster}'.")]
    private static partial void LogForeignCluster(ILogger logger, LogLevel level, NodeId sender, string senderCluster, string localCluster);

    [LoggerMessage(
        EventId = 1003,
        Message = "Dropped a malformed message from {Sender}.")]
    private static partial void LogMalformed(ILogger logger, LogLevel level, NodeId sender, Exception exception);

    [LoggerMessage(
        EventId = 1004,
        Message = "Dropped a message whose sender could not be read.")]
    private static partial void LogUnreadable(ILogger logger, LogLevel level, Exception exception);
}
