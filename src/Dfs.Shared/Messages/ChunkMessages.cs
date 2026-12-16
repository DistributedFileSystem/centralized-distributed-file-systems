namespace Dfs.Shared.Messages;

/// <summary>Header of a chunk write (0x40); the raw bytes follow in the chunk framing.</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Token">Write token.</param>
/// <param name="Size">Number of raw bytes that follow.</param>
/// <param name="Targets">Optional downstream Data Server addresses for stage 2 replication pipeline; null or omitted in stage 1.</param>
public sealed record WriteChunk(string RequestId, string ChunkId, string Token, long Size, ValueList<string>? Targets = null);

/// <summary>Response to <see cref="WriteChunk"/> (0xC0).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Number of bytes stored.</param>
/// <param name="Sha256">Lower-case hex SHA-256 computed by the Data Server.</param>
public sealed record WriteChunkResponse(string RequestId, string ChunkId, long Size, string Sha256);

/// <summary>Read a chunk (0x41).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Token">Read token.</param>
public sealed record ReadChunk(string RequestId, string ChunkId, string Token);

/// <summary>Header of the chunk read response (0xC1); the raw bytes follow in the chunk framing.</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Number of raw bytes that follow.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the chunk.</param>
public sealed record ReadChunkResponse(string RequestId, string ChunkId, long Size, string Sha256);

/// <summary>Metadata Server asks a Data Server to delete chunks (0x42).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="ChunkIds">Ids of the chunks to delete.</param>
/// <param name="Token">Signed metadata-server delete token.</param>
public sealed record DeleteChunk(string RequestId, ValueList<string> ChunkIds, string? Token = null);

/// <summary>Response to <see cref="DeleteChunk"/> (0xC2).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="Deleted">Number of chunks deleted.</param>
public sealed record DeleteChunkResponse(string RequestId, int Deleted);

/// <summary>Header of a stage 2 Data Server to Data Server chunk forward (0x70); the raw bytes follow in the chunk framing.</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Token">Write token.</param>
/// <param name="Size">Number of raw bytes that follow.</param>
/// <param name="Targets">Optional remaining downstream Data Server addresses in the replication pipeline.</param>
public sealed record ForwardChunk(string RequestId, string ChunkId, string Token, long Size, ValueList<string>? Targets = null);

/// <summary>Response to <see cref="ForwardChunk"/> (0xF0).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Number of bytes stored.</param>
/// <param name="Sha256">Lower-case hex SHA-256 computed by the Data Server.</param>
public sealed record ForwardChunkResponse(string RequestId, string ChunkId, long Size, string Sha256);

/// <summary>Metadata Server asks a Data Server to pull and copy a chunk from another Data Server (0x71).</summary>
/// <param name="RequestId">Correlation id (GUID string).</param>
/// <param name="ChunkId">Id of the chunk to copy.</param>
/// <param name="SourceAddress">ADVERTISE_HOST:PORT of the source Data Server holding the chunk.</param>
/// <param name="ExpectedSha256">Expected lower-case hex SHA-256 of the chunk.</param>
/// <param name="Token">Read token (<c>op = r</c>) signed by the Metadata Server for <paramref name="ChunkId"/> to read from <paramref name="SourceAddress"/>.</param>
public sealed record CopyChunk(string RequestId, string ChunkId, string SourceAddress, string ExpectedSha256, string Token);

/// <summary>Response to <see cref="CopyChunk"/> (0xF1).</summary>
/// <param name="RequestId">Correlation id of the request.</param>
/// <param name="ChunkId">Id of the chunk.</param>
/// <param name="Size">Number of bytes copied and stored.</param>
/// <param name="Sha256">Lower-case hex SHA-256 verified by the target Data Server.</param>
public sealed record CopyChunkResponse(string RequestId, string ChunkId, long Size, string Sha256);
