using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dfs.Shared.Commands;
using CommandAbortUpload = Dfs.Shared.Commands.AbortUpload;
using CommandBeginUpload = Dfs.Shared.Commands.BeginUpload;
using CommandCommitUpload = Dfs.Shared.Commands.CommitUpload;
using CreateFolder = Dfs.Shared.Commands.CreateFolder;
using CreateUser = Dfs.Shared.Commands.CreateUser;
using ResetPassword = Dfs.Shared.Commands.ResetPassword;
using DeleteItem = Dfs.Shared.Commands.DeleteItem;
using MoveItem = Dfs.Shared.Commands.MoveItem;
using RenameItem = Dfs.Shared.Commands.RenameItem;

namespace Dfs.Consensus;

/// <summary>
/// Deterministic UTF-8 JSON serializer/deserializer for supported <see cref="IMetadataCommand"/> types
/// replicated through the Raft log.
/// </summary>
public static class CommandCodec
{
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.FFFFFFFZ";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly Dictionary<string, Type> TypesByName = new(StringComparer.Ordinal)
    {
        ["CreateFolder"] = typeof(CreateFolder),
        ["RenameItem"] = typeof(RenameItem),
        ["MoveItem"] = typeof(MoveItem),
        ["DeleteItem"] = typeof(DeleteItem),
        ["CreateUser"] = typeof(CreateUser),
        ["SetUserDisabled"] = typeof(SetUserDisabled),
        ["ResetPassword"] = typeof(ResetPassword),
        ["CreateOrganization"] = typeof(CreateOrganization),
        ["DeleteOrganization"] = typeof(DeleteOrganization),
        ["SetOrganizationMember"] = typeof(SetOrganizationMember),
        ["SetWorkspaceQuota"] = typeof(SetWorkspaceQuota),
        ["CreateGroup"] = typeof(CreateGroup),
        ["DeleteGroup"] = typeof(DeleteGroup),
        ["SetGroupMember"] = typeof(SetGroupMember),
        ["CreateRole"] = typeof(CreateRole),
        ["UpdateRole"] = typeof(UpdateRole),
        ["SetGrant"] = typeof(SetGrant),
        ["RevokeGrant"] = typeof(RevokeGrant),
        ["CreateSession"] = typeof(CreateSession),
        ["DeleteSession"] = typeof(DeleteSession),
        ["RegisterDataServer"] = typeof(RegisterDataServer),
        ["MarkDataServersDead"] = typeof(MarkDataServersDead),
        ["UpdateHeartbeat"] = typeof(UpdateHeartbeat),
        ["RemoveExcessReplica"] = typeof(RemoveExcessReplica),
        ["AddChunkLocation"] = typeof(AddChunkLocation),
        ["RemoveChunkLocation"] = typeof(RemoveChunkLocation),
        ["BeginUpload"] = typeof(CommandBeginUpload),
        ["CommitUpload"] = typeof(CommandCommitUpload),
        ["AbortUpload"] = typeof(CommandAbortUpload),
        ["RecordAudit"] = typeof(RecordAudit),
    };

    private static readonly Dictionary<Type, string> NamesByType = TypesByName
        .ToDictionary(pair => pair.Value, pair => pair.Key);

    /// <summary>Returns true if the command type can be serialized and replicated.</summary>
    public static bool IsSupported(IMetadataCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return NamesByType.ContainsKey(command.GetType());
    }

    /// <summary>Serializes a supported command to deterministic UTF-8 JSON bytes.</summary>
    public static byte[] Serialize(IMetadataCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var type = command.GetType();
        if (!NamesByType.TryGetValue(type, out var name))
        {
            throw new NotSupportedException($"Unsupported metadata command type: {type.Name}.");
        }

        var data = JsonSerializer.SerializeToNode(command, type, Json)!.AsObject();
        data.Remove("at");

        var envelope = new JsonObject
        {
            ["type"] = name,
            ["at"] = command.At.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture),
            ["data"] = data,
        };

        return Encoding.UTF8.GetBytes(envelope.ToJsonString());
    }

    /// <summary>Deserializes a UTF-8 JSON command payload produced by <see cref="Serialize"/>.</summary>
    public static IMetadataCommand Deserialize(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            throw new InvalidDataException("Command payload must not be empty.");
        }

        var reader = new Utf8JsonReader(payload);
        var root = JsonNode.Parse(ref reader)?.AsObject()
            ?? throw new InvalidDataException("Command payload is not a valid JSON object.");

        var typeName = root["type"]?.GetValue<string>()
            ?? throw new InvalidDataException("Command payload is missing 'type'.");
        var at = root["at"]?.GetValue<string>()
            ?? throw new InvalidDataException("Command payload is missing 'at'.");
        var data = root["data"]?.AsObject()
            ?? throw new InvalidDataException("Command payload is missing 'data'.");

        if (!TypesByName.TryGetValue(typeName, out var clrType))
        {
            throw new NotSupportedException($"Unknown metadata command type '{typeName}'.");
        }

        data["at"] = at;
        var command = (IMetadataCommand?)data.Deserialize(clrType, Json);
        return command ?? throw new InvalidDataException($"Failed to deserialize command '{typeName}'.");
    }

    /// <summary>Deserializes a UTF-8 JSON command payload from a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public static IMetadataCommand Deserialize(ReadOnlyMemory<byte> payload) => Deserialize(payload.Span);
}
