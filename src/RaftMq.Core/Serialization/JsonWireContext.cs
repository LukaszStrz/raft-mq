using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RaftMq.Messages;

namespace RaftMq.Serialization;

/// <summary>
/// The source-generated System.Text.Json metadata for every message body (D-5). No reflection, so
/// the serializer stays trim and AOT safe.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false,
    MaxDepth = JsonMessageSerializer.MaxDepth,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    Converters =
    [
        typeof(NodeIdJsonConverter),
        typeof(ProposalIdJsonConverter),
        typeof(ClusterConfigurationJsonConverter),
        typeof(StrictEnumJsonConverter<LogEntryKind>),
        typeof(StrictEnumJsonConverter<ForwardProposalStatus>),
    ])]
[JsonSerializable(typeof(RequestVote))]
[JsonSerializable(typeof(RequestVoteResult))]
[JsonSerializable(typeof(AppendEntries))]
[JsonSerializable(typeof(AppendEntriesResult))]
[JsonSerializable(typeof(InstallSnapshot))]
[JsonSerializable(typeof(InstallSnapshotResult))]
[JsonSerializable(typeof(TimeoutNow))]
[JsonSerializable(typeof(ReadIndex))]
[JsonSerializable(typeof(ReadIndexResult))]
[JsonSerializable(typeof(ForwardProposal))]
[JsonSerializable(typeof(ForwardProposalResult))]
[JsonSerializable(typeof(Announce))]
[JsonSerializable(typeof(Heartbeat))]
[JsonSerializable(typeof(Leave))]
[JsonSerializable(typeof(BootstrapLock))]
[JsonSerializable(typeof(Removed))]
internal sealed partial class JsonWireContext : JsonSerializerContext
{
    /// <summary>
    /// Gets the options the serializer uses: the generated metadata, minus each body's
    /// <see cref="MessageBody.Type"/> property, which the envelope already carries.
    /// </summary>
    /// <remarks>
    /// Built on first use, not in this class's static initializer, because it needs
    /// the generated <c>Default</c> instance, which that initializer may not have set yet.
    /// </remarks>
    public static JsonSerializerOptions WireOptions => WireOptionsHolder.Value;

    private static JsonSerializerOptions CreateWireOptions()
    {
        var options = new JsonSerializerOptions(Default.Options)
        {
            TypeInfoResolver = Default.WithAddedModifier(RemoveBodyType),
        };
        options.MakeReadOnly();
        return options;
    }

    private static class WireOptionsHolder
    {
        public static readonly JsonSerializerOptions Value = CreateWireOptions();
    }

    private static void RemoveBodyType(JsonTypeInfo typeInfo)
    {
        if (!typeInfo.Type.IsAssignableTo(typeof(MessageBody)))
        {
            return;
        }

        for (var i = typeInfo.Properties.Count - 1; i >= 0; i--)
        {
            if (typeInfo.Properties[i].Name == "type")
            {
                typeInfo.Properties.RemoveAt(i);
            }
        }
    }
}
