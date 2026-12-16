using Dfs.Consensus;
using Dfs.Shared.Commands;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;

namespace Dfs.MetadataServer.Store;

/// <summary>
/// Thread-safe adapter exposing <see cref="SqliteMetadataState"/> as an <see cref="IMetadataStateApplier"/>
/// for <see cref="RaftMetadataStore"/>.
/// </summary>
public sealed class SqliteRaftStateAdapter : IMetadataStateApplier
{
    private readonly object _gate = new();
    private readonly string _sqlitePath;
    private SqliteMetadataState _state;
    private bool _disposed;

    public SqliteRaftStateAdapter(string sqlitePath)
    {
        if (string.IsNullOrWhiteSpace(sqlitePath))
        {
            throw new ArgumentException("SQLite path must be non-empty.", nameof(sqlitePath));
        }

        _sqlitePath = sqlitePath;
        _state = new SqliteMetadataState(sqlitePath);
    }

    /// <inheritdoc />
    public long AppliedSeq()
    {
        lock (_gate)
        {
            return _state.AppliedSeq();
        }
    }

    /// <inheritdoc />
    public CommandResult? Validate(IMetadataCommand command)
    {
        lock (_gate)
        {
            return _state.Validate(command);
        }
    }

    /// <inheritdoc />
    public void Apply(long seq, IMetadataCommand command)
    {
        lock (_gate)
        {
            _state.Apply(seq, command);
        }
    }

    /// <inheritdoc />
    public void AdvanceAppliedSeq(long seq)
    {
        lock (_gate)
        {
            _state.AdvanceAppliedSeq(seq);
        }
    }

    /// <inheritdoc />
    public void BackupTo(string destinationPath)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _state.BackupTo(destinationPath);
        }
    }

    /// <inheritdoc />
    public void RestoreFromSnapshot(string snapshotPath)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (string.IsNullOrWhiteSpace(snapshotPath) || SnapshotManager.TryReadSqliteSeq(snapshotPath) is null)
            {
                throw new InvalidDataException("Snapshot file is corrupt or not a valid SQLite metadata database.");
            }

            var restored = false;
            _state.Dispose();
            try
            {
                SnapshotManager.RestoreSnapshot(snapshotPath, _sqlitePath);
                _state = new SqliteMetadataState(_sqlitePath);
                restored = true;
            }
            finally
            {
                if (!restored)
                {
                    try
                    {
                        _state = new SqliteMetadataState(_sqlitePath);
                    }
                    catch
                    {
                        // Preserve original exception if reopening fails.
                    }
                }
            }
        }
    }

    /// <summary>Marks alive data servers whose last heartbeat is older than <paramref name="cutoff"/> as Dead.</summary>
    public int MarkDeadServers(DateTime cutoff)
    {
        lock (_gate)
        {
            return _state.MarkDeadServers(cutoff);
        }
    }

    /// <summary>Returns the subset of <paramref name="chunkIds"/> that are not known in the metadata store.</summary>
    public IReadOnlyList<string> GetUnknownChunkIds(IEnumerable<string> chunkIds)
    {
        lock (_gate)
        {
            return _state.GetUnknownChunkIds(chunkIds);
        }
    }

    public IReadOnlyList<string> GetExcessReplicaChunkIds(string nodeId, IEnumerable<string> chunkIds, int replicationFactor)
    {
        lock (_gate) return _state.GetExcessReplicaChunkIds(nodeId, chunkIds, replicationFactor);
    }

    public bool CanDeleteUnassignedReplica(string nodeId, string chunkId, int replicationFactor)
    {
        lock (_gate) return _state.CanDeleteUnassignedReplica(nodeId, chunkId, replicationFactor);
    }

    /// <summary>Lists committed chunks with at least one alive replica and fewer than <paramref name="replicationFactor"/> alive replicas, ordered by fewest alive replicas first.</summary>
    public IReadOnlyList<RepairCandidateChunk> GetUnderReplicatedChunks(int replicationFactor)
    {
        lock (_gate) return _state.GetUnderReplicatedChunks(replicationFactor);
    }

    /// <summary>Returns true if the chunk is still live in the metadata store.</summary>
    public bool IsChunkLive(string chunkId)
    {
        lock (_gate)
        {
            return _state.IsChunkLive(chunkId);
        }
    }

    /// <summary>Lists in-flight uploads created at or before <paramref name="cutoffUtc"/>.</summary>
    public IReadOnlyList<UploadRecord> ListExpiredUploads(DateTime cutoffUtc)
    {
        lock (_gate)
        {
            return _state.ListExpiredUploads(cutoffUtc);
        }
    }

    /// <inheritdoc />
    public Task<ItemInfo?> FindItemByPathAsync(string path, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindItemByPath(path), cancellationToken);

    /// <inheritdoc />
    public Task<ItemInfo?> FindItemByIdAsync(string itemId, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindItemById(itemId), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<ItemInfo>> ListChildrenAsync(string folderId, CancellationToken cancellationToken = default) =>
        Read(() => _state.ListChildren(folderId), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string itemId, CancellationToken cancellationToken = default) =>
        Read(() => _state.ListVersions(itemId), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<ChunkRecord>> GetVersionChunksAsync(string itemId, int version, CancellationToken cancellationToken = default) =>
        Read(() => _state.GetVersionChunks(itemId, version), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<ChunkLocationRecord>> GetVersionChunkLocationsAsync(string itemId, int version, CancellationToken cancellationToken = default) =>
        Read(() => _state.GetVersionChunkLocations(itemId, version), cancellationToken);

    /// <inheritdoc />
    public Task<UploadRecord?> FindUploadAsync(string uploadId, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindUpload(uploadId), cancellationToken);

    /// <inheritdoc />
    public Task<UserCredentials?> FindUserByNameAsync(string username, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindUserByName(username), cancellationToken);

    /// <inheritdoc />
    public Task<UserCredentials?> FindUserByIdAsync(string userId, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindUserById(userId), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default) =>
        Read(() => _state.ListUsers(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default) =>
        Read(() => _state.ListGroups(), cancellationToken);

    public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) =>
        Read(() => _state.ListOrganizations(), cancellationToken);

    public Task<OrganizationInfo?> FindOrganizationByIdAsync(string organizationId, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindOrganizationById(organizationId), cancellationToken);

    public Task<OrganizationInfo?> FindOrganizationBySlugAsync(string slug, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindOrganizationBySlug(slug), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default) =>
        Read(() => _state.ListRoles(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? itemId, string? subjectId, bool systemOnly, CancellationToken cancellationToken = default) =>
        Read(() => _state.ListGrants(itemId, subjectId, systemOnly), cancellationToken);

    /// <inheritdoc />
    public Task<SessionRecord?> FindSessionAsync(string token, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindSession(token), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<DataServerInfo>> ListDataServersAsync(CancellationToken cancellationToken = default) =>
        Read(() => _state.ListDataServers(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from, DateTime? to, string? userId, int limit, CancellationToken cancellationToken = default) =>
        Read(() => _state.ListAudit(from, to, userId, limit), cancellationToken);

    /// <inheritdoc />
    public Task<WorkspaceRecord?> FindWorkspaceByUserIdAsync(string userId, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindWorkspaceByUserId(userId), cancellationToken);

    /// <inheritdoc />
    public Task<WorkspaceRecord?> FindWorkspaceByItemIdAsync(string itemId, CancellationToken cancellationToken = default) =>
        Read(() => _state.FindWorkspaceByItemId(itemId), cancellationToken);

    /// <inheritdoc />
    public Task<long> GetWorkspacePendingBytesAsync(string userId, CancellationToken cancellationToken = default) =>
        Read(() => _state.GetWorkspacePendingBytes(userId), cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _state.Dispose();
        }
    }

    /// <summary>Returns true if the given server address still holds a live replica of the chunk.</summary>
    public bool IsReplicaLive(string serverAddress, string chunkId)
    {
        lock (_gate) return _state.IsReplicaLive(serverAddress, chunkId);
    }

    /// <summary>Returns chunk IDs assigned to <paramref name="nodeId"/> that were absent from its chunk report and not in-flight.</summary>
    public IReadOnlyList<string> GetMissingChunkIdsForNode(string nodeId, IEnumerable<string> reportedChunkIds)
    {
        lock (_gate) return _state.GetMissingChunkIdsForNode(nodeId, reportedChunkIds);
    }

    /// <summary>Returns bytes reserved per Data Server address by currently active in-flight uploads.</summary>
    public IReadOnlyDictionary<string, long> GetInFlightReservedBytesByServer()
    {
        lock (_gate) return _state.GetInFlightReservedBytesByServer();
    }

    private Task<T> Read<T>(Func<T> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(read());
        }
    }
}
