namespace Dfs.Shared.Messages;

/// <summary>Start an upload of a new file or a new version (0x30).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="Session">Session token.</param>
/// <param name="Path">Absolute path of the file.</param>
/// <param name="Size">Size of the file in bytes.</param>
/// <param name="BaseVersion">Version the change is based on; 0 for a new file.</param>
public sealed record CreateUpload(string RequestId, string Session, string Path, long Size, int BaseVersion);

/// <summary>Response to <see cref="CreateUpload"/> (0xB0).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="UploadId">Id of the upload.</param>
/// <param name="ChunkSize">Chunk size in bytes.</param>
/// <param name="Chunks">Chunks to write, each with locations and a write token.</param>
public sealed record CreateUploadResponse(string RequestId, string UploadId, int ChunkSize, ValueList<UploadChunk> Chunks);

/// <summary>Commit an upload after all chunks are written (0x31).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="Session">Session token.</param>
/// <param name="UploadId">Id of the upload.</param>
/// <param name="Checksums">One checksum per chunk of the upload.</param>
public sealed record CommitUpload(string RequestId, string Session, string UploadId, ValueList<ChecksumInfo> Checksums);

/// <summary>Response to <see cref="CommitUpload"/> (0xB1).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="Item">The file after the commit.</param>
/// <param name="Version">The new version number.</param>
public sealed record CommitUploadResponse(string RequestId, ItemInfo Item, int Version);

/// <summary>Abort an upload (0x32).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="Session">Session token.</param>
/// <param name="UploadId">Id of the upload.</param>
public sealed record AbortUpload(string RequestId, string Session, string UploadId);

/// <summary>Response to <see cref="AbortUpload"/> (0xB2).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
public sealed record AbortUploadResponse(string RequestId);

/// <summary>Open a version of a file for reading (0x33, permission file.read).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="Session">Session token.</param>
/// <param name="Path">Absolute path of the file.</param>
/// <param name="Version">Version to open; 0 means the current version.</param>
public sealed record Open(string RequestId, string Session, string Path, int Version = 0);

/// <summary>Response to <see cref="Open"/> (0xB3).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="Item">The file.</param>
/// <param name="Version">The version opened.</param>
/// <param name="Size">Size of the version in bytes.</param>
/// <param name="ChunkSize">Chunk size in bytes.</param>
/// <param name="Chunks">Chunks to read, each with locations and a read token.</param>
public sealed record OpenResponse(string RequestId, ItemInfo Item, int Version, long Size, int ChunkSize, ValueList<OpenChunk> Chunks);

/// <summary>Report a replica that failed a read or checksum verification (0x34).</summary>
public sealed record ReportBadReplica(string RequestId, string Session, string ItemId, int Version, string ChunkId, string Server, string Reason);

/// <summary>Acknowledges a replica failure report (0xB4).</summary>
public sealed record ReportBadReplicaResponse(string RequestId);

/// <summary>Query per-chunk replication status for a file version (0x35, permission file.read).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="Session">Session token.</param>
/// <param name="FileId">Id of the file item.</param>
/// <param name="Version">Version to inspect; 0 means the current version.</param>
public sealed record ReplicationStatus(string RequestId, string Session, string FileId, int Version = 0);

/// <summary>Details of one stored replica for a chunk, including dead or unregistered Data Servers.</summary>
/// <param name="NodeId">Data Server node id from <c>chunk_locations</c>.</param>
/// <param name="Address">Registered endpoint address (<c>host:port</c>), or null when no Data Server record exists.</param>
/// <param name="Status">Current server liveness (<c>Alive</c> / <c>Dead</c>), or null when no Data Server record exists.</param>
/// <param name="Host">Normalized host identifier extracted from <paramref name="Address"/>, or null if unknown.</param>
/// <param name="PlacementDomain">Placement domain used to evaluate distinct-host spread, or null if unknown.</param>
/// <param name="ServerRegistered">True when a matching Data Server record exists in metadata.</param>
public sealed record ChunkReplicaInfo(
    string NodeId,
    string? Address,
    DataServerStatus? Status,
    string? Host,
    string? PlacementDomain,
    bool ServerRegistered);

/// <summary>Replication health details for a single chunk in a file version.</summary>
/// <param name="Index">Zero-based index of the chunk within the file version.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Size of the chunk in bytes.</param>
/// <param name="TargetReplicas">Target replication factor from Metadata Server configuration.</param>
/// <param name="TotalReplicas">Total recorded replicas (including dead or unregistered servers).</param>
/// <param name="AliveReplicas">Number of replicas hosted on <c>Alive</c> Data Servers.</param>
/// <param name="DistinctAliveHosts">Number of distinct normalized hosts among <c>Alive</c> replicas.</param>
/// <param name="PlacementSatisfied">True when alive replicas satisfy target count and distinct-host policy.</param>
/// <param name="Status">Computed health status for this chunk.</param>
/// <param name="Replicas">All recorded replicas for this chunk (dead and unregistered replicas are retained).</param>
public sealed record ChunkReplicationStatus(
    int Index,
    string ChunkId,
    long Size,
    int TargetReplicas,
    int TotalReplicas,
    int AliveReplicas,
    int DistinctAliveHosts,
    bool PlacementSatisfied,
    ReplicationHealth Status,
    ValueList<ChunkReplicaInfo> Replicas,
    string? FilePath = null,
    int FileVersion = 0,
    string? FileId = null);

/// <summary>Response to <see cref="ReplicationStatus"/> (0xB5) summarizing file and per-chunk replication health.</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="Item">The inspected file item.</param>
/// <param name="Version">Resolved file version number.</param>
/// <param name="ReplicationFactor">Configured target replication factor.</param>
/// <param name="AllowSameHostReplicas">Whether multiple replicas on the same host are permitted by server config.</param>
/// <param name="Status">Overall replication health aggregated across all chunks.</param>
/// <param name="HealthyChunks">Count of chunks in <see cref="ReplicationHealth.Healthy"/> state.</param>
/// <param name="UnderReplicatedChunks">Count of chunks in <see cref="ReplicationHealth.UnderReplicated"/> state.</param>
/// <param name="UnavailableChunks">Count of chunks in <see cref="ReplicationHealth.Unavailable"/> state.</param>
/// <param name="OverReplicatedChunks">Count of chunks in <see cref="ReplicationHealth.OverReplicated"/> state.</param>
/// <param name="Chunks">Ordered per-chunk replication status entries.</param>
public sealed record ReplicationStatusResponse(
    string RequestId,
    ItemInfo Item,
    int Version,
    int ReplicationFactor,
    bool AllowSameHostReplicas,
    ReplicationHealth Status,
    int HealthyChunks,
    int UnderReplicatedChunks,
    int UnavailableChunks,
    int OverReplicatedChunks,
    ValueList<ChunkReplicationStatus> Chunks);
