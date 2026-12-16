namespace Dfs.Shared.Messages;

/// <summary>Short user reference returned by Login.</summary>
/// <param name="Id">Id of the user.</param>
/// <param name="Username">Login name.</param>
public sealed record UserRef(string Id, string Username);

/// <summary>User as returned by the admin messages (never carries hash or salt).</summary>
/// <param name="Id">Id of the user.</param>
/// <param name="Username">Login name.</param>
/// <param name="Disabled">True when the user is disabled.</param>
/// <param name="GroupIds">Ids of the groups of the user.</param>
/// <param name="UsedBytes">Bytes currently used in the user's personal workspace.</param>
/// <param name="QuotaLimitBytes">Configured quota limit in bytes for the user's personal workspace (0 when no workspace).</param>
public sealed record UserInfo(string Id, string Username, bool Disabled, ValueList<string> GroupIds, long UsedBytes = 0, long QuotaLimitBytes = 0);

/// <summary>Group with its members.</summary>
/// <param name="Id">Id of the group.</param>
/// <param name="Name">Name of the group.</param>
/// <param name="MemberIds">Ids of the member users.</param>
public sealed record GroupInfo(string Id, string Name, ValueList<string> MemberIds, string? OrganizationId = null);

/// <summary>Role with its permissions.</summary>
/// <param name="Id">Id of the role.</param>
/// <param name="Name">Name of the role.</param>
/// <param name="Scope">System or item scope.</param>
/// <param name="BuiltIn">True for a built-in role, which cannot be changed.</param>
/// <param name="Permissions">Permission names (see Dfs.Shared.Security.Permission).</param>
public sealed record RoleInfo(string Id, string Name, RoleScope Scope, bool BuiltIn, ValueList<string> Permissions);

/// <summary>Role granted to a user or group, system wide (Path and ItemId null) or on one item.</summary>
/// <param name="Id">Id of the grant.</param>
/// <param name="RoleId">Id of the granted role.</param>
/// <param name="SubjectType">User or group.</param>
/// <param name="SubjectId">Id of the user or group.</param>
/// <param name="Path">Path of the item; null for a system grant.</param>
/// <param name="ItemId">Id of the item; null for a system grant.</param>
public sealed record GrantInfo(string Id, string RoleId, SubjectType SubjectType, string SubjectId, string? Path, string? ItemId);

/// <summary>One audit log entry.</summary>
/// <param name="Seq">Increasing sequence number.</param>
/// <param name="Time">UTC time of the action.</param>
/// <param name="UserId">Id of the user who acted.</param>
/// <param name="Action">Name of the message.</param>
/// <param name="Target">Path or id the action was applied to.</param>
/// <param name="Allowed">True when the action was allowed.</param>
public sealed record AuditEntry(long Seq, DateTime Time, string UserId, string Action, string Target, bool Allowed, string? Details = null);

/// <summary>State of a Data Server as seen by the Metadata Server.</summary>
/// <param name="NodeId">Id of the Data Server.</param>
/// <param name="Address">ADVERTISE_HOST:PORT of the Data Server.</param>
/// <param name="Status">Alive or Dead.</param>
/// <param name="CapacityBytes">Total capacity in bytes.</param>
/// <param name="FreeBytes">Free bytes.</param>
/// <param name="ChunkCount">Number of chunks stored.</param>
/// <summary>Single heartbeat sample point for real-time node health sparklines.</summary>
/// <param name="Timestamp">UTC timestamp of the heartbeat sample.</param>
/// <param name="IntervalSeconds">Seconds elapsed since the previous heartbeat (or nominal interval).</param>
/// <param name="Alive">True when the node was reachable at this sample.</param>
public sealed record HeartbeatSample(DateTime Timestamp, double IntervalSeconds, bool Alive);

/// <summary>Live process and container resource telemetry reported by a cluster node.</summary>
/// <param name="CpuPercent">Process CPU utilization percentage (0-100).</param>
/// <param name="RamUsedBytes">Process working set in bytes.</param>
/// <param name="RamTotalBytes">Container/host available memory limit in bytes.</param>
/// <param name="NetRxBytesPerSec">Network receive throughput in bytes per second.</param>
/// <param name="NetTxBytesPerSec">Network transmit throughput in bytes per second.</param>
/// <param name="UptimeSeconds">Node process uptime in seconds.</param>
/// <param name="ActiveRequests">Current number of in-flight requests/connections.</param>
/// <param name="ErrorCount">Cumulative error count since process startup.</param>
/// <param name="CapturedAt">UTC timestamp when this snapshot was captured.</param>
/// <param name="RecentLogs">Ring buffer of recent important infrastructure log lines.</param>
public sealed record NodeTelemetry(
    double CpuPercent,
    long RamUsedBytes,
    long RamTotalBytes,
    long NetRxBytesPerSec,
    long NetTxBytesPerSec,
    long UptimeSeconds,
    int ActiveRequests,
    long ErrorCount,
    DateTime CapturedAt,
    ValueList<string> RecentLogs);

/// <summary>State of a Data Server as seen by the Metadata Server.</summary>
/// <param name="NodeId">Id of the Data Server.</param>
/// <param name="Address">ADVERTISE_HOST:PORT of the Data Server.</param>
/// <param name="Status">Alive or Dead.</param>
/// <param name="CapacityBytes">Total capacity in bytes.</param>
/// <param name="FreeBytes">Free bytes.</param>
/// <param name="ChunkCount">Number of chunks stored.</param>
/// <param name="LastHeartbeat">UTC time of the last heartbeat.</param>
/// <param name="Telemetry">Last reported resource telemetry (frozen when Dead).</param>
/// <param name="HeartbeatHistory">Recent heartbeat timeline samples (up to 30).</param>
public sealed record DataServerInfo(
    string NodeId,
    string Address,
    DataServerStatus Status,
    long CapacityBytes,
    long FreeBytes,
    int ChunkCount,
    DateTime LastHeartbeat,
    NodeTelemetry? Telemetry = null,
    ValueList<HeartbeatSample>? HeartbeatHistory = null);

/// <summary>State of a Metadata Server node in the Raft cluster (stage 2).</summary>
/// <param name="NodeId">Id of the Metadata Server node.</param>
/// <param name="Address">ADVERTISE_HOST:PORT of the Metadata Server node.</param>
/// <param name="Role">Current Raft role (<see cref="MetadataNodeRole"/>).</param>
/// <param name="IsLeader">True when this node is the current Raft leader.</param>
/// <param name="Term">Current Raft term.</param>
/// <param name="Health">Reachability / health status (<see cref="MetadataNodeHealth"/>); defaults to <see cref="MetadataNodeHealth.Unknown"/> when omitted.</param>
/// <param name="AppliedSeq">Last applied Raft metadata log sequence number (0 when unavailable or down).</param>
/// <param name="Telemetry">Live resource telemetry when available (always populated for the responding Leader).</param>
/// <param name="HeartbeatHistory">Recent availability timeline samples (up to 30).</param>
public sealed record MetadataNodeInfo(
    string NodeId,
    string Address,
    MetadataNodeRole Role,
    bool IsLeader,
    long Term,
    MetadataNodeHealth Health = MetadataNodeHealth.Unknown,
    long AppliedSeq = 0,
    NodeTelemetry? Telemetry = null,
    ValueList<HeartbeatSample>? HeartbeatHistory = null);

/// <summary>File or folder.</summary>
/// <param name="Id">Id of the item.</param>
/// <param name="Path">Absolute path.</param>
/// <param name="Name">Name of the last path segment.</param>
/// <param name="Kind">File or folder.</param>
/// <param name="Size">Size in bytes; 0 for a folder.</param>
/// <param name="OwnerId">Id of the owner user.</param>
/// <param name="CurrentVersion">Current version; 0 for a folder.</param>
/// <param name="ModifiedAt">UTC time of the last change.</param>
/// <param name="OwnerUsername">Resolved login username of the owner user when available.</param>
public sealed record ItemInfo(string Id, string Path, string Name, ItemKind Kind, long Size, string OwnerId, int CurrentVersion, DateTime ModifiedAt, string? OwnerUsername = null);

/// <summary>One retained version of a file.</summary>
/// <param name="Version">Version number starting at 1.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="CreatedBy">Id of the user who created the version.</param>
/// <param name="CreatedAt">UTC creation time.</param>
/// <param name="ChunkCount">Number of chunks.</param>
public sealed record VersionInfo(int Version, long Size, string CreatedBy, DateTime CreatedAt, int ChunkCount);

/// <summary>Chunk to write, with its write token.</summary>
/// <param name="Index">Zero-based index of the chunk in the file.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Servers">Addresses of the Data Servers to write to (always a list).</param>
/// <param name="Token">Write token.</param>
public sealed record UploadChunk(int Index, string ChunkId, ValueList<string> Servers, string Token);

/// <summary>Chunk to read, with its read token.</summary>
/// <param name="Index">Zero-based index of the chunk in the file.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the chunk.</param>
/// <param name="Servers">Addresses of the Data Servers holding the chunk (always a list).</param>
/// <param name="Token">Read token.</param>
public sealed record OpenChunk(int Index, string ChunkId, long Size, string Sha256, ValueList<string> Servers, string Token);

/// <summary>Size and SHA-256 of an uploaded chunk.</summary>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the chunk.</param>
public sealed record ChecksumInfo(string ChunkId, long Size, string Sha256);

/// <summary>Chunk held by a Data Server.</summary>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the chunk.</param>
public sealed record ChunkInfo(string ChunkId, long Size, string Sha256);

/// <summary>Short group reference returned when picking share recipients.</summary>
/// <param name="Id">Id of the group.</param>
/// <param name="Name">Name of the group.</param>
public sealed record GroupRef(string Id, string Name);

/// <summary>Workspace root and quota usage summary for the signed-in user.</summary>
/// <param name="UserId">Id of the user.</param>
/// <param name="HomePath">Root path of the workspace (<c>/home/&lt;username&gt;</c> or <c>/</c> for admin).</param>
/// <param name="RootItemId">Item id of the workspace root (<c>root</c> for admin).</param>
/// <param name="QuotaLimitBytes">Configured quota limit in bytes (0 when unlimited for admin root).</param>
/// <param name="UsedBytes">Committed storage bytes currently used in the workspace.</param>
/// <param name="PendingBytes">Reserved bytes for in-flight uploads in the workspace.</param>
/// <param name="IsAdmin">True when the user holds a system Admin grant with global root access.</param>
public sealed record WorkspaceInfo(string UserId, string HomePath, string RootItemId, long QuotaLimitBytes, long UsedBytes, long PendingBytes, bool IsAdmin);

/// <summary>Item shared with the current user outside their home workspace.</summary>
/// <param name="Item">Shared folder or file metadata.</param>
/// <param name="RoleId">Effective granted role id.</param>
/// <param name="RoleName">Effective granted role display name.</param>
/// <param name="OwnerUsername">Username of the item or workspace owner.</param>
public sealed record SharedFolderInfo(ItemInfo Item, string RoleId, string RoleName, string OwnerUsername);

/// <summary>Multi-tenant organization summary and membership.</summary>
/// <param name="Id">Unique organization id.</param>
/// <param name="Name">Display name of the organization.</param>
/// <param name="Slug">URL-safe unique slug used in <c>/orgs/&lt;slug&gt;</c>.</param>
/// <param name="RootPath">Namespace root path of the organization (<c>/orgs/&lt;slug&gt;</c>).</param>
/// <param name="MemberIds">User ids belonging to this organization.</param>
/// <param name="CreatedAt">UTC creation timestamp.</param>
public sealed record OrganizationInfo(string Id, string Name, string Slug, string RootPath, ValueList<string> MemberIds, DateTime CreatedAt);
