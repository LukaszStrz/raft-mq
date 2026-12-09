using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RaftMq.Messages;

namespace RaftMq.Serialization;

/// <summary>
/// The default <see cref="IMessageSerializer"/>: UTF-8 JSON written with System.Text.Json source
/// generation (D-5), so messages stay readable in the broker's management UI and no reflection is
/// used.
/// </summary>
/// <remarks>
/// <para>
/// An envelope is one JSON object with the fields <c>v</c>, <c>cluster</c>, <c>from</c>, <c>to</c>
/// (left out for a broadcast), <c>type</c>, <c>term</c>, <c>incarnation</c> and <c>body</c>. Node ids
/// are 32-character hex strings, enums are member names, byte payloads are base64 and body fields
/// are camelCase.
/// </para>
/// <para>
/// Reading is strict: every field must be present once with the right JSON type, enums must be
/// defined names, and nothing may follow the envelope. Unknown fields are ignored. The class is stateless
/// and thread-safe.
/// </para>
/// </remarks>
public sealed class JsonMessageSerializer : IMessageSerializer
{
    /// <summary>The deepest JSON nesting accepted, for the envelope and its body alike.</summary>
    internal const int MaxDepth = 16;

    private static readonly JsonReaderOptions ReaderOptions = new() { MaxDepth = MaxDepth };

    /// <summary>
    /// Gets a shared instance.
    /// </summary>
    public static JsonMessageSerializer Default { get; } = new();

    /// <inheritdoc/>
    public byte[] Serialize(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("v", envelope.Version.ToString());
            writer.WriteString("cluster", envelope.Cluster);
            writer.WriteString("from", envelope.From.ToString());
            if (envelope.To is { } to)
            {
                writer.WriteString("to", to.ToString());
            }

            writer.WriteString("type", envelope.Type.ToString());
            writer.WriteNumber("term", envelope.Term);
            writer.WriteString("incarnation", envelope.Incarnation);
            writer.WritePropertyName("body");
            WriteBody(writer, envelope.Body);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <inheritdoc/>
    public EnvelopeHeader ReadHeader(ReadOnlyMemory<byte> payload)
    {
        try
        {
            var fields = ReadFields(payload.Span, headerOnly: true);
            return new EnvelopeHeader(fields.Version!.Value, fields.Cluster!, fields.From!.Value);
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            throw Malformed(ex);
        }
    }

    /// <inheritdoc/>
    public Envelope Deserialize(ReadOnlyMemory<byte> payload)
    {
        try
        {
            var fields = ReadFields(payload.Span, headerOnly: false);
            var body = ReadBody(fields.Type!.Value, payload.Span[fields.BodyStart..fields.BodyEnd]);
            return new Envelope(
                fields.Version!.Value,
                fields.Cluster!,
                fields.From!.Value,
                fields.To,
                fields.Term!.Value,
                fields.Incarnation!,
                body);
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            throw Malformed(ex);
        }
    }

    private static bool IsMalformed(Exception ex) =>
        ex is JsonException or ArgumentException or FormatException or OverflowException or InvalidOperationException;

    private static FormatException Malformed(Exception inner) =>
        new($"The payload is not a valid raft-mq envelope: {inner.Message}", inner);

    private static EnvelopeFields ReadFields(ReadOnlySpan<byte> payload, bool headerOnly)
    {
        var reader = new Utf8JsonReader(payload, ReaderOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new FormatException("Expected a JSON object.");
        }

        var fields = default(EnvelopeFields);
        var toSeen = false;
        while (true)
        {
            if (!reader.Read())
            {
                throw new FormatException("The envelope is truncated.");
            }

            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.ValueTextEquals("v"u8))
            {
                Next(ref reader);
                fields.Version = Once(fields.Version, ProtocolVersion.TryParse(ReadString(ref reader), out var version)
                    ? version
                    : throw new FormatException("'v' is not a major.minor version."), "v");
            }
            else if (reader.ValueTextEquals("cluster"u8))
            {
                Next(ref reader);
                fields.Cluster = Once(fields.Cluster, ReadString(ref reader), "cluster");
            }
            else if (reader.ValueTextEquals("from"u8))
            {
                Next(ref reader);
                fields.From = Once(fields.From, ReadNodeId(ref reader, "from"), "from");
            }
            else if (reader.ValueTextEquals("to"u8))
            {
                Next(ref reader);
                if (toSeen)
                {
                    throw new FormatException("'to' appears twice.");
                }

                toSeen = true;
                fields.To = reader.TokenType == JsonTokenType.Null ? null : ReadNodeId(ref reader, "to");
            }
            else if (reader.ValueTextEquals("type"u8))
            {
                Next(ref reader);
                fields.Type = Once(fields.Type, EnumNames<MessageType>.TryParse(ReadString(ref reader), out var type)
                    ? type
                    : throw new FormatException("'type' is not a known message type."), "type");
            }
            else if (reader.ValueTextEquals("term"u8))
            {
                Next(ref reader);
                fields.Term = Once(fields.Term, reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var term)
                    ? term
                    : throw new FormatException("'term' is not a 64-bit integer."), "term");
            }
            else if (reader.ValueTextEquals("incarnation"u8))
            {
                Next(ref reader);
                fields.Incarnation = Once(fields.Incarnation, ReadString(ref reader), "incarnation");
            }
            else if (reader.ValueTextEquals("body"u8))
            {
                Next(ref reader);
                if (fields.BodyEnd != 0)
                {
                    throw new FormatException("'body' appears twice.");
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new FormatException("'body' is not an object.");
                }

                fields.BodyStart = checked((int)reader.TokenStartIndex);
                reader.Skip();
                fields.BodyEnd = checked((int)reader.BytesConsumed);
            }
            else
            {
                Next(ref reader);
                reader.Skip();
            }

            if (headerOnly && fields.Version is not null && fields.Cluster is not null && fields.From is not null)
            {
                return fields;
            }
        }

        if (reader.Read())
        {
            throw new FormatException("Unexpected data after the envelope.");
        }

        if (fields.Version is null || fields.Cluster is null || fields.From is null)
        {
            throw new FormatException("The envelope needs 'v', 'cluster' and 'from'.");
        }

        if (fields.Type is null || fields.Term is null || fields.Incarnation is null || fields.BodyEnd == 0)
        {
            throw new FormatException("The envelope needs 'type', 'term', 'incarnation' and 'body'.");
        }

        return fields;
    }

    private static void Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new FormatException("The envelope is truncated.");
        }
    }

    private static T Once<T>(T? current, T value, string name)
    {
        return current is null ? value : throw new FormatException($"'{name}' appears twice.");
    }

    private static string ReadString(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.String
            ? reader.GetString()!
            : throw new FormatException("Expected a string.");

    private static NodeId ReadNodeId(ref Utf8JsonReader reader, string name) =>
        NodeId.TryParse(ReadString(ref reader), out var id) && id != default
            ? id
            : throw new FormatException($"'{name}' is not a valid node id.");

    private static void WriteBody(Utf8JsonWriter writer, MessageBody body)
    {
        switch (body)
        {
            case RequestVote b: Write(writer, b); break;
            case RequestVoteResult b: Write(writer, b); break;
            case AppendEntries b: Write(writer, b); break;
            case AppendEntriesResult b: Write(writer, b); break;
            case InstallSnapshot b: Write(writer, b); break;
            case InstallSnapshotResult b: Write(writer, b); break;
            case TimeoutNow b: Write(writer, b); break;
            case ReadIndex b: Write(writer, b); break;
            case ReadIndexResult b: Write(writer, b); break;
            case ForwardProposal b: Write(writer, b); break;
            case ForwardProposalResult b: Write(writer, b); break;
            case Announce b: Write(writer, b); break;
            case Heartbeat b: Write(writer, b); break;
            case Leave b: Write(writer, b); break;
            case BootstrapLock b: Write(writer, b); break;
            case Removed b: Write(writer, b); break;
            default: throw new ArgumentException($"Unknown message body {body.GetType()}.", nameof(body));
        }
    }

    private static MessageBody ReadBody(MessageType type, ReadOnlySpan<byte> json) => type switch
    {
        MessageType.RequestVote => Read<RequestVote>(json),
        MessageType.RequestVoteResult => Read<RequestVoteResult>(json),
        MessageType.AppendEntries => Read<AppendEntries>(json),
        MessageType.AppendEntriesResult => Read<AppendEntriesResult>(json),
        MessageType.InstallSnapshot => Read<InstallSnapshot>(json),
        MessageType.InstallSnapshotResult => Read<InstallSnapshotResult>(json),
        MessageType.TimeoutNow => Read<TimeoutNow>(json),
        MessageType.ReadIndex => Read<ReadIndex>(json),
        MessageType.ReadIndexResult => Read<ReadIndexResult>(json),
        MessageType.ForwardProposal => Read<ForwardProposal>(json),
        MessageType.ForwardProposalResult => Read<ForwardProposalResult>(json),
        MessageType.Announce => Read<Announce>(json),
        MessageType.Heartbeat => Read<Heartbeat>(json),
        MessageType.Leave => Read<Leave>(json),
        MessageType.BootstrapLock => Read<BootstrapLock>(json),
        MessageType.Removed => Read<Removed>(json),
        _ => throw new FormatException($"Unknown message type {type}."),
    };

    private static void Write<T>(Utf8JsonWriter writer, T body)
        where T : MessageBody =>
        JsonSerializer.Serialize(writer, body, BodyInfo<T>.Value);

    private static T Read<T>(ReadOnlySpan<byte> json)
        where T : MessageBody =>
        JsonSerializer.Deserialize(json, BodyInfo<T>.Value) ?? throw new FormatException("'body' is null.");

    private static class BodyInfo<T>
    {
#if NET11_0_OR_GREATER
        public static readonly JsonTypeInfo<T> Value = JsonWireContext.WireOptions.GetTypeInfo<T>();
#else
        public static readonly JsonTypeInfo<T> Value = (JsonTypeInfo<T>)JsonWireContext.WireOptions.GetTypeInfo(typeof(T));
#endif
    }

    private struct EnvelopeFields
    {
        public ProtocolVersion? Version;
        public string? Cluster;
        public NodeId? From;
        public NodeId? To;
        public MessageType? Type;
        public long? Term;
        public string? Incarnation;
        public int BodyStart;
        public int BodyEnd;
    }
}
