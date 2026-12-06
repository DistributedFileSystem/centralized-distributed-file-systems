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
    private readonly SqliteMetadataState _state;
    private bool _disposed;

    public SqliteRaftStateAdapter(string sqlitePath)
    {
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

    /// <summary>Marks alive data servers whose last heartbeat is older than <paramref name="cutoff"/> as Dead.</summary>
    public int MarkDeadServers(DateTime cutoff)
    {
        lock (_gate)
        {
            return _state.MarkDeadServers(cutoff);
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

    private Task<T> Read<T>(Func<T> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(read());
        }
    }
}
