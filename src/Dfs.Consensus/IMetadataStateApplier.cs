using Dfs.Shared.Commands;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;

namespace Dfs.Consensus;

/// <summary>
/// Abstraction over the local deterministic metadata state machine (SQLite in production)
/// used by <see cref="RaftMetadataStateMachine"/> and <see cref="RaftMetadataStore"/>.
/// </summary>
public interface IMetadataStateApplier : IDisposable
{
    /// <summary>Gets the last applied log sequence number (0 when empty).</summary>
    long AppliedSeq();

    /// <summary>Validates a command against current state without mutating it; returns null when valid.</summary>
    CommandResult? Validate(IMetadataCommand command);

    /// <summary>Applies a committed command at the given monotonic log sequence number.</summary>
    void Apply(long seq, IMetadataCommand command);

    /// <summary>Atomically advances <c>applied_seq</c> when a committed log entry is deterministically rejected.</summary>
    void AdvanceAppliedSeq(long seq);

    /// <summary>Creates a consistent point-in-time backup of the metadata state at <paramref name="destinationPath"/>.</summary>
    void BackupTo(string destinationPath);

    /// <summary>Validates and atomically restores metadata state from the snapshot file at <paramref name="snapshotPath"/>.</summary>
    void RestoreFromSnapshot(string snapshotPath);

    Task<ItemInfo?> FindItemByPathAsync(string path, CancellationToken cancellationToken = default);
    Task<ItemInfo?> FindItemByIdAsync(string itemId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ItemInfo>> ListChildrenAsync(string folderId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string itemId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ChunkRecord>> GetVersionChunksAsync(string itemId, int version, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ChunkLocationRecord>> GetVersionChunkLocationsAsync(string itemId, int version, CancellationToken cancellationToken = default);
    Task<UploadRecord?> FindUploadAsync(string uploadId, CancellationToken cancellationToken = default);
    Task<UserCredentials?> FindUserByNameAsync(string username, CancellationToken cancellationToken = default);
    Task<UserCredentials?> FindUserByIdAsync(string userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default);
    Task<OrganizationInfo?> FindOrganizationByIdAsync(string organizationId, CancellationToken cancellationToken = default);
    Task<OrganizationInfo?> FindOrganizationBySlugAsync(string slug, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? itemId, string? subjectId, bool systemOnly, CancellationToken cancellationToken = default);
    Task<SessionRecord?> FindSessionAsync(string token, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataServerInfo>> ListDataServersAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from, DateTime? to, string? userId, int limit, CancellationToken cancellationToken = default);
    Task<WorkspaceRecord?> FindWorkspaceByUserIdAsync(string userId, CancellationToken cancellationToken = default);
    Task<WorkspaceRecord?> FindWorkspaceByItemIdAsync(string itemId, CancellationToken cancellationToken = default);
    Task<long> GetWorkspacePendingBytesAsync(string userId, CancellationToken cancellationToken = default);
}
