using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RaftMq.Serialization;

/// <summary>
/// Writes a <see cref="NodeId"/> as its 32-character hex text and rejects the all-zero id.
/// </summary>
internal sealed class NodeIdJsonConverter : JsonConverter<NodeId>
{
    public override NodeId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && NodeId.TryParse(reader.GetString(), out var id) && id != default
            ? id
            : throw new JsonException("Expected a node id.");

    public override void Write(Utf8JsonWriter writer, NodeId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>
/// Writes a <see cref="ProposalId"/> as <c>{"clientId": "...", "sequence": n}</c>.
/// </summary>
internal sealed class ProposalIdJsonConverter : JsonConverter<ProposalId>
{
    public override ProposalId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected a proposal id object.");
        }

        Guid? clientId = null;
        long? sequence = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "clientId":
                    clientId = clientId is null && reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var guid)
                        ? guid
                        : throw new JsonException("'clientId' must be one GUID string.");
                    break;
                case "sequence":
                    sequence = sequence is null && reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number)
                        ? number
                        : throw new JsonException("'sequence' must be one 64-bit integer.");
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (clientId is null || sequence is null)
        {
            throw new JsonException("A proposal id needs clientId and sequence.");
        }

        return new ProposalId(clientId.Value, sequence.Value);
    }

    public override void Write(Utf8JsonWriter writer, ProposalId value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("clientId", value.ClientId);
        writer.WriteNumber("sequence", value.Sequence);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Writes a <see cref="ClusterConfiguration"/> as <c>{"voters": [...], "learners": [...], "tombstones": [...]}</c>.
/// </summary>
internal sealed class ClusterConfigurationJsonConverter : JsonConverter<ClusterConfiguration>
{
    private static readonly NodeIdJsonConverter NodeIds = new();

    public override ClusterConfiguration Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected a cluster configuration object.");
        }

        ImmutableArray<NodeId>? voters = null;
        ImmutableArray<NodeId>? learners = null;
        ImmutableArray<NodeId>? tombstones = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "voters":
                    voters = voters is null ? ReadIds(ref reader, options) : throw Duplicate("voters");
                    break;
                case "learners":
                    learners = learners is null ? ReadIds(ref reader, options) : throw Duplicate("learners");
                    break;
                case "tombstones":
                    tombstones = tombstones is null ? ReadIds(ref reader, options) : throw Duplicate("tombstones");
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (voters is null || learners is null || tombstones is null)
        {
            throw new JsonException("A cluster configuration needs voters, learners and tombstones.");
        }

        return new ClusterConfiguration(voters.Value, learners.Value, tombstones.Value);
    }

    public override void Write(Utf8JsonWriter writer, ClusterConfiguration value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        WriteIds(writer, "voters", value.Voters, options);
        WriteIds(writer, "learners", value.Learners, options);
        WriteIds(writer, "tombstones", value.Tombstones, options);
        writer.WriteEndObject();
    }

    private static JsonException Duplicate(string name) => new($"'{name}' appears twice.");

    private static ImmutableArray<NodeId> ReadIds(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected an array of node ids.");
        }

        var ids = ImmutableArray.CreateBuilder<NodeId>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            ids.Add(NodeIds.Read(ref reader, typeof(NodeId), options));
        }

        return ids.ToImmutable();
    }

    private static void WriteIds(Utf8JsonWriter writer, string name, ImmutableSortedSet<NodeId> ids, JsonSerializerOptions options)
    {
        writer.WriteStartArray(name);
        foreach (var id in ids)
        {
            NodeIds.Write(writer, id, options);
        }

        writer.WriteEndArray();
    }
}

/// <summary>
/// Writes an enum by member name and reads only defined names, never numbers.
/// </summary>
/// <typeparam name="TEnum">The enum type.</typeparam>
internal sealed class StrictEnumJsonConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && EnumNames<TEnum>.TryParse(reader.GetString(), out var value)
            ? value
            : throw new JsonException($"Expected a {typeof(TEnum).Name} name.");

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>
/// Parses the exact, case-sensitive names of an enum's defined members, and nothing else.
/// </summary>
/// <typeparam name="TEnum">The enum type.</typeparam>
internal static class EnumNames<TEnum>
    where TEnum : struct, Enum
{
    private static readonly Dictionary<string, TEnum> Values =
        Enum.GetValues<TEnum>().ToDictionary(value => value.ToString(), StringComparer.Ordinal);

    public static bool TryParse(string? name, out TEnum value)
    {
        if (name is not null && Values.TryGetValue(name, out value))
        {
            return true;
        }

        value = default;
        return false;
    }
}
