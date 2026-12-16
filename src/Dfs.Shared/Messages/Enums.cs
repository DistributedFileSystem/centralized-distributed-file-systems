using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dfs.Shared.Messages;

/// <summary>Kind of node that sends or answers a <c>Hello</c>.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum NodeType
{
    /// <summary>A client (SDK or desktop app).</summary>
    Client,
    /// <summary>A Metadata Server.</summary>
    Metadata,
    /// <summary>A Data Server.</summary>
    Data,
}

/// <summary>Kind of a namespace item.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum ItemKind
{
    /// <summary>A file.</summary>
    File,
    /// <summary>A folder.</summary>
    Folder,
}

/// <summary>Scope of a role.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum RoleScope
{
    /// <summary>Contains system permissions only.</summary>
    System,
    /// <summary>Contains organization-level and item permissions scoped to an organization.</summary>
    Organization,
    /// <summary>Contains folder and file permissions only.</summary>
    Item,
}

/// <summary>Kind of the subject of a grant.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum SubjectType
{
    /// <summary>A single user.</summary>
    User,
    /// <summary>A group; applies to all its members.</summary>
    Group,
}

/// <summary>Liveness of a Data Server.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DataServerStatus
{
    /// <summary>Heartbeats are arriving.</summary>
    Alive,
    /// <summary>Three heartbeats in a row were missed.</summary>
    Dead,
}

/// <summary>Raft role of a Metadata Server node (stage 2).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MetadataNodeRole
{
    /// <summary>Node is the current Raft leader.</summary>
    Leader,
    /// <summary>Node is a Raft follower.</summary>
    Follower,
    /// <summary>Node is a Raft candidate in an election.</summary>
    Candidate,
}

/// <summary>Reachability / health status of a Metadata Server node (stage 2).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MetadataNodeHealth
{
    /// <summary>Node is reachable / online.</summary>
    Alive,
    /// <summary>Node is unreachable / offline.</summary>
    Down,
    /// <summary>Node health cannot be determined.</summary>
    Unknown,
}

/// <summary>Replication health state for a chunk or file version (stage 2).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReplicationHealth
{
    /// <summary>Alive replicas satisfy the target replication factor and distinct-host placement policy.</summary>
    Healthy,
    /// <summary>At least one replica is alive, but fewer than target replicas or distinct hosts are satisfied.</summary>
    UnderReplicated,
    /// <summary>Zero alive replicas remain; the chunk or file version cannot currently be read.</summary>
    Unavailable,
    /// <summary>More alive replicas exist than the configured target replication factor.</summary>
    OverReplicated,
}

/// <summary>Error code carried by <see cref="ErrorResponse"/> and <see cref="DfsException"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ErrorCode
{
    /// <summary>Not logged in, wrong username or password, or session expired.</summary>
    Unauthorized,
    /// <summary>The user lacks the required permission.</summary>
    Forbidden,
    /// <summary>Path, upload, version or chunk does not exist.</summary>
    NotFound,
    /// <summary>The name already exists in the folder.</summary>
    AlreadyExists,
    /// <summary>The file changed since <c>baseVersion</c>.</summary>
    Conflict,
    /// <summary>Malformed request, invalid path, missing field, message before Hello, or size over the limit.</summary>
    BadRequest,
    /// <summary>The data token has a wrong signature, operation or chunk id.</summary>
    TokenInvalid,
    /// <summary>The data token is expired.</summary>
    TokenExpired,
    /// <summary>A required Data Server is dead or too few are alive.</summary>
    Unavailable,
    /// <summary>Wrong protocol version.</summary>
    VersionMismatch,
    /// <summary>Unexpected server error; the client may retry.</summary>
    Internal,
    /// <summary>Stage 2: the node is not the leader; <c>details.leader</c> holds the leader address.</summary>
    NotLeader,
    /// <summary>Stage 2: the workspace storage quota limit has been exceeded.</summary>
    QuotaExceeded,
}

/// <summary>Writes enum names in camelCase, as protocol.md shows for <c>kind</c>, <c>scope</c>, <c>subjectType</c>, <c>nodeType</c>.</summary>
internal sealed class CamelCaseEnumConverter : JsonStringEnumConverter
{
    public CamelCaseEnumConverter() : base(JsonNamingPolicy.CamelCase)
    {
    }
}
