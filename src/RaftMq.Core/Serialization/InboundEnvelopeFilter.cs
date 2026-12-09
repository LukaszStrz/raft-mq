using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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

    private readonly ConcurrentDictionary<(DropReason Reason, NodeId Sender), byte> warned = new();
    private readonly string clusterName;
    private readonly ProtocolVersion version;
    private readonly IMessageSerializer serializer;
    private readonly ILogger logger;

    /// <summary>
    /// Creates a filter.
    /// </summary>
    /// <param name="clusterName">The local cluster's name.</param>
    /// <param name="version">The local protocol version, normally <see cref="ProtocolVersion.Current"/>.</param>
    /// <param name="serializer">Reads the payloads.</param>
    /// <param name="logger">Receives a warning per kind of drop and sender.</param>
    public InboundEnvelopeFilter(string clusterName, ProtocolVersion version, IMessageSerializer serializer, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(clusterName);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(logger);
        this.clusterName = clusterName;
        this.version = version;
        this.serializer = serializer;
        this.logger = logger;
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
    public bool TryAccept(ReadOnlyMemory<byte> payload, [NotNullWhen(true)] out Envelope? envelope)
    {
        envelope = null;

        EnvelopeHeader header;
        try
        {
            header = serializer.ReadHeader(payload);
        }
        catch (FormatException ex)
        {
            var level = Level(DropReason.Malformed, default);
            LogUnreadable(logger, level, ex);

            return false;
        }

        if (header.Version != version)
        {
            var level = Level(DropReason.VersionMismatch, header.From);
            LogVersionMismatch(logger, level, header.From, header.Version, version);
            return false;
        }

        if (!string.Equals(header.Cluster, clusterName, StringComparison.Ordinal))
        {
            var level = Level(DropReason.ForeignCluster, header.From);
            LogForeignCluster(logger, level, header.From, header.Cluster, clusterName);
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
            LogMalformed(logger, level, header.From, ex);
            return false;
        }
    }

    private LogLevel Level(DropReason reason, NodeId sender) =>
        ShouldWarn(reason, sender) ? LogLevel.Warning : LogLevel.Debug;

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
