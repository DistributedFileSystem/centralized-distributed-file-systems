using Dfs.Shared.Messages;

namespace Dfs.Shared.Commands;

/// <summary>Register a Data Server or update its address.</summary>
/// <param name="NodeId">Id of the Data Server.</param>
/// <param name="Address">ADVERTISE_HOST:PORT of the Data Server.</param>
/// <param name="CapacityBytes">Total capacity in bytes.</param>
/// <param name="FreeBytes">Free bytes.</param>
/// <param name="At">UTC time decided before logging.</param>
public sealed record RegisterDataServer(string NodeId, string Address, long CapacityBytes, long FreeBytes, DateTime At) : IMetadataCommand;

/// <summary>Record a Data Server heartbeat.</summary>
/// <param name="NodeId">Id of the Data Server.</param>
/// <param name="FreeBytes">Free bytes.</param>
/// <param name="ChunkCount">Number of chunks stored.</param>
/// <param name="At">UTC time decided before logging.</param>
public sealed record UpdateHeartbeat(string NodeId, long FreeBytes, int ChunkCount, DateTime At) : IMetadataCommand;

/// <summary>Remove a replica only when enough other live locations remain.</summary>
/// <param name="NodeId">Id of the Data Server losing the excess replica.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="ReplicationFactor">Configured target replication factor.</param>
/// <param name="At">UTC time decided before logging.</param>
public sealed record RemoveExcessReplica(string NodeId, string ChunkId, int ReplicationFactor, DateTime At) : IMetadataCommand;

/// <summary>Record a newly copied chunk replica location after verified repair.</summary>
/// <param name="NodeId">Id of the destination Data Server holding the copied replica.</param>
/// <param name="ChunkId">Id of the repaired chunk.</param>
/// <param name="At">UTC time decided before logging.</param>
public sealed record AddChunkLocation(string NodeId, string ChunkId, DateTime At) : IMetadataCommand;

/// <summary>Remove a stale or corrupted chunk replica location deterministically.</summary>
/// <param name="NodeId">Id of the Data Server no longer holding the replica.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="At">UTC time decided before logging.</param>
public sealed record RemoveChunkLocation(string NodeId, string ChunkId, DateTime At) : IMetadataCommand;

/// <summary>Marks one or more data servers as Dead deterministically through consensus.</summary>
/// <param name="NodeIds">Data server node ids to mark dead.</param>
/// <param name="At">UTC timestamp when the servers were marked dead.</param>
public sealed record MarkDataServersDead(ValueList<string> NodeIds, DateTime At) : IMetadataCommand;
