using System.Globalization;
using System.Text.Json;
using Dfs.MetadataServer.Handlers;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;
using CreateFolder = Dfs.Shared.Commands.CreateFolder;
using CreateUser = Dfs.Shared.Commands.CreateUser;
using DeleteItem = Dfs.Shared.Commands.DeleteItem;
using MoveItem = Dfs.Shared.Commands.MoveItem;
using RenameItem = Dfs.Shared.Commands.RenameItem;
using CreateRole = Dfs.Shared.Commands.CreateRole;
using CreateGroup = Dfs.Shared.Commands.CreateGroup;
using CreateOrganization = Dfs.Shared.Commands.CreateOrganization;
using DeleteOrganization = Dfs.Shared.Commands.DeleteOrganization;
using SetOrganizationMember = Dfs.Shared.Commands.SetOrganizationMember;
using DeleteGroup = Dfs.Shared.Commands.DeleteGroup;
using SetGroupMember = Dfs.Shared.Commands.SetGroupMember;
using UpdateRole = Dfs.Shared.Commands.UpdateRole;
using RevokeGrant = Dfs.Shared.Commands.RevokeGrant;
using SetUserDisabled = Dfs.Shared.Commands.SetUserDisabled;
using CommandResetPassword = Dfs.Shared.Commands.ResetPassword;
using CommandBeginUpload = Dfs.Shared.Commands.BeginUpload;
using CommandCommitUpload = Dfs.Shared.Commands.CommitUpload;
using CommandAbortUpload = Dfs.Shared.Commands.AbortUpload;
using Microsoft.Data.Sqlite;

namespace Dfs.MetadataServer.Store;

/// <summary>SQLite state derived from the op log.</summary>
internal sealed class SqliteMetadataState : IDisposable
{
    /// <summary>Id of the root folder; top-level items have this parent.</summary>
    public const string RootId = "root";

    /// <summary>Id of the system-managed <c>/home</c> folder containing user workspaces.</summary>
    public const string HomeRootId = "home-root";
    public const string OrgsRootId = "orgs-root";

    /// <summary>Name of the <c>/home</c> folder.</summary>
    public const string HomeFolderName = "home";

    /// <summary>Default 5 GiB storage quota per user workspace.</summary>
    public const long DefaultWorkspaceQuotaBytes = 5L * 1024 * 1024 * 1024;

    private const string BootstrapUserId = "u-bootstrap-admin";
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.FFFFFFFZ";
    private const string ItemColumns = "id, parent_id, name, kind, owner_id, current_version, size, modified_at";

    private readonly SqliteConnection _db;

    public SqliteMetadataState(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        MetadataSchema.Initialize(_db);
    }

    /// <summary>Gets the seq of the last applied op log line.</summary>
    public long AppliedSeq() => (long)Scalar("SELECT seq FROM applied_seq WHERE id = 1")!;

    /// <summary>Atomically advances <c>applied_seq</c> to <paramref name="seq"/> when greater than the current value.</summary>
    public void AdvanceAppliedSeq(long seq) =>
        Exec("UPDATE applied_seq SET seq = $s WHERE id = 1 AND seq < $s", ("$s", seq));

    /// <summary>Creates a consistent point-in-time SQLite backup at <paramref name="destinationPath"/> using the SQLite Backup API.</summary>
    public void BackupTo(string destinationPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using (var checkpoint = _db.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }

        var destConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Pooling = false,
        }.ToString();

        using var dest = new SqliteConnection(destConnStr);
        dest.Open();
        _db.BackupDatabase(dest);
        dest.Close();
    }

    /// <summary>Checks a command against the current state; returns a failed result or null when it is acceptable.</summary>
    public CommandResult? Validate(IMetadataCommand command) => command switch
    {
        CreateFolder c => ValidateFolder(c),
        RenameItem c => ValidateRename(c),
        MoveItem c => ValidateMove(c),
        DeleteItem c => ValidateDelete(c),
        CreateUser c => ValidateCreateUser(c),
        SetUserDisabled c => ValidateSetUserDisabled(c),
        CommandResetPassword c => ValidateResetPassword(c),
        CreateGroup c => ValidateGroup(c),
        DeleteGroup c => ValidateDeleteGroup(c),
        CreateOrganization c => ValidateOrganization(c),
        SetWorkspaceQuota c => ValidateSetWorkspaceQuota(c),
        DeleteOrganization c => ValidateDeleteOrganization(c),
        SetOrganizationMember c => ValidateOrganizationMember(c),
        SetGroupMember c => ValidateGroupMember(c),
        CreateRole c => ValidateRole(c),
        UpdateRole c => ValidateRoleUpdate(c),
        SetGrant c => ValidateGrant(c),
        RevokeGrant c => string.IsNullOrWhiteSpace(c.GrantId)
            ? CommandResult.Fail(ErrorCode.BadRequest, "Invalid grant id.")
            : Scalar("SELECT 1 FROM grants WHERE id = $id", ("$id", c.GrantId)) is null
                ? CommandResult.Fail(ErrorCode.NotFound, "Grant not found.") : null,
        CreateSession c => ValidateSession(c),
        DeleteSession => null,
        RegisterDataServer c => ValidateRegisterDataServer(c),
        MarkDataServersDead c => c.NodeIds is null || c.NodeIds.Count == 0
            ? CommandResult.Fail(ErrorCode.BadRequest, "NodeIds must not be empty.") : null,
        UpdateHeartbeat c => ValidateUpdateHeartbeat(c),
        RemoveExcessReplica c => ValidateRemoveExcessReplica(c),
        AddChunkLocation c => ValidateAddChunkLocation(c),
        RemoveChunkLocation c => ValidateRemoveChunkLocation(c),
        CommandBeginUpload c => ValidateBeginUpload(c),
        CommandCommitUpload c => ValidateCommitUpload(c),
        CommandAbortUpload c => ValidateAbortUpload(c),
        RecordAudit c => string.IsNullOrWhiteSpace(c.UserId) || string.IsNullOrWhiteSpace(c.Action) || string.IsNullOrWhiteSpace(c.Target)
            ? CommandResult.Fail(ErrorCode.BadRequest, "Audit user, action and target are required.") : null,
        _ => CommandResult.Fail(ErrorCode.BadRequest, $"Unsupported command {command.GetType().Name}."),
    };

    /// <summary>Applies a logged command and records its seq, in one transaction.</summary>
    public void Apply(long seq, IMetadataCommand command)
    {
        using var tx = _db.BeginTransaction();
        switch (command)
        {
            case CreateFolder c:
                Exec(
                    "INSERT INTO items (id, parent_id, name, kind, owner_id, current_version, size, modified_at) VALUES ($id, $p, $n, 'Folder', $o, 0, 0, $t)",
                    ("$id", c.ItemId), ("$p", c.ParentId), ("$n", c.Name), ("$o", c.OwnerId), ("$t", Format(c.At)));
                // The Owner grant is derived from this command in the same transaction.
                Exec("INSERT INTO grants (id, role_id, subject_type, subject_id, item_id) " +
                     "SELECT $grant, $role, 'User', $owner, $item " +
                     "WHERE EXISTS (SELECT 1 FROM roles WHERE id = $role) " +
                     "AND EXISTS (SELECT 1 FROM users WHERE id = $owner)",
                    ("$grant", "g-owner-" + c.ItemId), ("$role", BuiltInRoles.OwnerId),
                    ("$owner", c.OwnerId), ("$item", c.ItemId));
                break;
            case RenameItem c:
                Exec(
                    "UPDATE items SET name = $n, modified_at = $t WHERE id = $id",
                    ("$n", c.NewName), ("$t", Format(c.At)), ("$id", c.ItemId));
                break;
            case MoveItem c:
            {
                var srcWs = FindWorkspaceOwnerUserIdForItemOrParent(c.ItemId);
                var dstWs = FindWorkspaceOwnerUserIdForItemOrParent(c.NewParentId);
                var movedBytes = !string.Equals(srcWs, dstWs, StringComparison.Ordinal)
                    ? ComputeSubtreeVersionBytes(c.ItemId)
                    : 0L;
                Exec(
                    "UPDATE items SET parent_id = $p, modified_at = $t WHERE id = $id",
                    ("$p", c.NewParentId), ("$t", Format(c.At)), ("$id", c.ItemId));
                if (movedBytes > 0 && !string.Equals(srcWs, dstWs, StringComparison.Ordinal))
                {
                    if (!string.IsNullOrEmpty(srcWs))
                    {
                        Exec("UPDATE workspaces SET used_bytes = MAX(0, used_bytes - $m) WHERE user_id = $u",
                            ("$m", movedBytes), ("$u", srcWs));
                    }
                    if (!string.IsNullOrEmpty(dstWs))
                    {
                        Exec("UPDATE workspaces SET used_bytes = used_bytes + $m WHERE user_id = $u",
                            ("$m", movedBytes), ("$u", dstWs));
                    }
                }
                break;
            }
            case DeleteItem c:
                DeleteSubtree(c.ItemId);
                break;
            case CreateUser c:
                Exec(
                    "INSERT INTO users (id, username, password_hash, salt, disabled, created_at) VALUES ($id, $u, $h, $s, 0, $t)",
                    ("$id", c.UserId), ("$u", c.Username), ("$h", c.PasswordHash), ("$s", c.Salt), ("$t", Format(c.At)));
                ProvisionWorkspaceForUser(c);
                break;
            case SetUserDisabled c:
                Exec("UPDATE users SET disabled = $disabled WHERE id = $id", ("$disabled", c.Disabled ? 1 : 0), ("$id", c.UserId));
                break;
            case CommandResetPassword c:
                Exec("UPDATE users SET password_hash = $hash, salt = $salt WHERE id = $id",
                    ("$hash", c.PasswordHash), ("$salt", c.Salt), ("$id", c.UserId));
                Exec("DELETE FROM sessions WHERE user_id = $id", ("$id", c.UserId));
                break;
            case CreateOrganization c:
                ApplyCreateOrganization(c);
                break;
            case SetWorkspaceQuota c:
                ApplySetWorkspaceQuota(c);
                break;
            case DeleteOrganization c:
                var delRootId = Scalar("SELECT root_item_id FROM organizations WHERE id = $id", ("$id", c.OrganizationId)) as string;
                Exec("DELETE FROM grants WHERE subject_type = 'Group' AND subject_id IN (SELECT id FROM groups WHERE organization_id = $id)", ("$id", c.OrganizationId));
                Exec("DELETE FROM group_members WHERE group_id IN (SELECT id FROM groups WHERE organization_id = $id)", ("$id", c.OrganizationId));
                Exec("DELETE FROM groups WHERE organization_id = $id", ("$id", c.OrganizationId));
                Exec("DELETE FROM grants WHERE item_id = (SELECT root_item_id FROM organizations WHERE id = $id)", ("$id", c.OrganizationId));
                Exec("DELETE FROM organization_members WHERE org_id = $id", ("$id", c.OrganizationId));
                Exec("DELETE FROM organizations WHERE id = $id", ("$id", c.OrganizationId));
                if (delRootId is not null)
                {
                    DeleteSubtree(delRootId);
                }
                break;
            case SetOrganizationMember c:
                if (c.Member)
                    Exec("INSERT OR IGNORE INTO organization_members (org_id, user_id) VALUES ($o, $u)", ("$o", c.OrganizationId), ("$u", c.UserId));
                else
                {
                    Exec("DELETE FROM group_members WHERE user_id = $u AND group_id IN (SELECT id FROM groups WHERE organization_id = $o)", ("$o", c.OrganizationId), ("$u", c.UserId));
                    Exec("DELETE FROM organization_members WHERE org_id = $o AND user_id = $u", ("$o", c.OrganizationId), ("$u", c.UserId));
                }
                break;
            case CreateGroup c:
                Exec("INSERT INTO groups (id, name, organization_id) VALUES ($id, $name, $org)", ("$id", c.GroupId), ("$name", c.Name), ("$org", (object?)c.OrganizationId ?? DBNull.Value));
                break;
            case DeleteGroup c:
                Exec("DELETE FROM grants WHERE subject_type = 'Group' AND subject_id = $id", ("$id", c.GroupId));
                Exec("DELETE FROM group_members WHERE group_id = $id", ("$id", c.GroupId));
                Exec("DELETE FROM groups WHERE id = $id", ("$id", c.GroupId));
                break;
            case SetGroupMember c:
                if (c.Member)
                    Exec("INSERT OR IGNORE INTO group_members (group_id, user_id) VALUES ($group, $user)",
                        ("$group", c.GroupId), ("$user", c.UserId));
                else
                    Exec("DELETE FROM group_members WHERE group_id = $group AND user_id = $user",
                        ("$group", c.GroupId), ("$user", c.UserId));
                break;
            case CreateRole c:
                Exec("INSERT INTO roles (id, name, scope) VALUES ($id, $name, $scope)",
                    ("$id", c.RoleId), ("$name", c.Name), ("$scope", c.Scope.ToString()));
                foreach (var permission in c.Permissions)
                    Exec("INSERT INTO role_permissions (role_id, permission) VALUES ($id, $permission)",
                        ("$id", c.RoleId), ("$permission", permission));
                break;
            case UpdateRole c:
                Exec("DELETE FROM role_permissions WHERE role_id = $id", ("$id", c.RoleId));
                foreach (var permission in c.Permissions)
                    Exec("INSERT INTO role_permissions (role_id, permission) VALUES ($id, $permission)",
                        ("$id", c.RoleId), ("$permission", permission));
                break;
            case SetGrant c:
                Exec("INSERT INTO grants (id, role_id, subject_type, subject_id, item_id) VALUES ($id, $role, $type, $subject, $item)",
                    ("$id", c.GrantId), ("$role", c.RoleId), ("$type", c.SubjectType.ToString()),
                    ("$subject", c.SubjectId), ("$item", (object?)c.ItemId ?? DBNull.Value));
                break;
            case RevokeGrant c:
                Exec("DELETE FROM grants WHERE id = $id", ("$id", c.GrantId));
                break;
            case CreateSession c:
                Exec("INSERT INTO sessions (token, user_id, expires_at) VALUES ($token, $user, $expiry)",
                    ("$token", c.SessionToken), ("$user", c.UserId), ("$expiry", Format(c.ExpiresAt)));
                break;
            case DeleteSession c:
                Exec("DELETE FROM sessions WHERE token = $token", ("$token", c.SessionToken));
                break;
            case MarkDataServersDead c:
                foreach (var nodeId in c.NodeIds)
                {
                    if (!string.IsNullOrWhiteSpace(nodeId))
                    {
                        Exec("UPDATE data_servers SET status = 'Dead' WHERE id = $id AND status = 'Alive'", ("$id", nodeId));
                    }
                }
                break;
            case RegisterDataServer c:
                Exec(
                    """
                    INSERT INTO data_servers (id, address, status, capacity_bytes, free_bytes, chunk_count, last_heartbeat)
                    VALUES ($id, $addr, 'Alive', $cap, $free, 0, $t)
                    ON CONFLICT(id) DO UPDATE SET
                        address = $addr,
                        status = 'Alive',
                        capacity_bytes = $cap,
                        free_bytes = $free,
                        last_heartbeat = $t
                    """,
                    ("$id", c.NodeId), ("$addr", c.Address), ("$cap", c.CapacityBytes),
                    ("$free", c.FreeBytes), ("$t", Format(c.At)));
                break;
            case UpdateHeartbeat c:
                Exec(
                    """
                    UPDATE data_servers
                    SET free_bytes = $free, chunk_count = $chunks, status = 'Alive', last_heartbeat = $t
                    WHERE id = $id
                    """,
                    ("$id", c.NodeId), ("$free", c.FreeBytes), ("$chunks", c.ChunkCount), ("$t", Format(c.At)));
                break;
            case RemoveExcessReplica c:
                Exec("DELETE FROM chunk_locations WHERE chunk_id = $chunk AND server_id = $server",
                    ("$chunk", c.ChunkId), ("$server", c.NodeId));
                break;
            case AddChunkLocation c:
                Exec("INSERT OR IGNORE INTO chunk_locations (chunk_id, server_id) VALUES ($chunk, $server)",
                    ("$chunk", c.ChunkId), ("$server", c.NodeId));
                break;
            case RemoveChunkLocation c:
                Exec("DELETE FROM chunk_locations WHERE chunk_id = $chunk AND server_id = $server",
                    ("$chunk", c.ChunkId), ("$server", c.NodeId));
                break;
            case CommandBeginUpload c:
                var chunksJson = JsonSerializer.Serialize(c.Chunks.ToList(), FrameSerialization.JsonOptions);
                var uploadWsUserId = FindWorkspaceOwnerUserIdForItemOrParent(c.ParentId) ?? string.Empty;
                Exec(
                    """
                    INSERT INTO uploads (id, item_id, parent_id, name, base_version, size, chunk_size, created_by, created_at, chunks_json, workspace_user_id)
                    VALUES ($id, $item, $parent, $name, $base, $size, $chunkSize, $by, $at, $json, $ws)
                    """,
                    ("$id", c.UploadId), ("$item", c.ItemId), ("$parent", c.ParentId), ("$name", c.Name),
                    ("$base", c.BaseVersion), ("$size", c.Size), ("$chunkSize", c.ChunkSize),
                    ("$by", c.CreatedBy), ("$at", Format(c.At)), ("$json", chunksJson), ("$ws", uploadWsUserId));
                break;
            case CommandCommitUpload c:
                var upload = FindUpload(c.UploadId);
                if (upload is null) throw new InvalidOperationException($"Upload '{c.UploadId}' not found during apply.");
                var commitWsUserId = (Scalar("SELECT workspace_user_id FROM uploads WHERE id = $id", ("$id", c.UploadId)) as string);
                if (string.IsNullOrEmpty(commitWsUserId))
                {
                    commitWsUserId = FindWorkspaceOwnerUserIdForItemOrParent(upload.ParentId);
                }
                var newVersion = upload.BaseVersion + 1;
                var itemExists = Scalar("SELECT 1 FROM items WHERE id = $id", ("$id", upload.ItemId)) is not null;
                if (itemExists)
                {
                    Exec(
                        "UPDATE items SET current_version = $v, size = $s, modified_at = $t WHERE id = $id",
                        ("$v", newVersion), ("$s", upload.Size), ("$t", Format(c.At)), ("$id", upload.ItemId));
                }
                else
                {
                    Exec(
                        "INSERT INTO items (id, parent_id, name, kind, owner_id, current_version, size, modified_at) VALUES ($id, $p, $n, 'File', $o, $v, $s, $t)",
                        ("$id", upload.ItemId), ("$p", upload.ParentId), ("$n", upload.Name), ("$o", upload.CreatedBy),
                        ("$v", newVersion), ("$s", upload.Size), ("$t", Format(c.At)));
                    // The Owner grant is derived from this command in the same transaction.
                    Exec("INSERT INTO grants (id, role_id, subject_type, subject_id, item_id) " +
                         "SELECT $grant, $role, 'User', $owner, $item " +
                         "WHERE EXISTS (SELECT 1 FROM roles WHERE id = $role) " +
                         "AND EXISTS (SELECT 1 FROM users WHERE id = $owner)",
                        ("$grant", "g-owner-" + upload.ItemId), ("$role", BuiltInRoles.OwnerId),
                        ("$owner", upload.CreatedBy), ("$item", upload.ItemId));
                }

                Exec(
                    "INSERT INTO file_versions (item_id, version, size, created_by, created_at) VALUES ($id, $v, $s, $by, $at)",
                    ("$id", upload.ItemId), ("$v", newVersion), ("$s", upload.Size), ("$by", upload.CreatedBy), ("$at", Format(c.At)));

                var checksumsByChunkId = c.Checksums.ToDictionary(cs => cs.ChunkId);
                for (var i = 0; i < upload.Chunks.Count; i++)
                {
                    var planned = upload.Chunks[i];
                    var cs = checksumsByChunkId[planned.ChunkId];
                    Exec(
                        "INSERT INTO chunks (id, size, sha256) VALUES ($id, $s, $sha) ON CONFLICT(id) DO UPDATE SET size = $s, sha256 = $sha",
                        ("$id", cs.ChunkId), ("$s", cs.Size), ("$sha", cs.Sha256));
                    Exec(
                        "INSERT INTO version_chunks (item_id, version, idx, chunk_id) VALUES ($item, $v, $idx, $chunk)",
                        ("$item", upload.ItemId), ("$v", newVersion), ("$idx", planned.Index), ("$chunk", cs.ChunkId));

                    foreach (var serverAddr in planned.Servers)
                    {
                        var serverId = Scalar("SELECT id FROM data_servers WHERE address = $addr OR id = $addr ORDER BY CASE WHEN status = 'Alive' THEN 0 ELSE 1 END, last_heartbeat DESC, id ASC LIMIT 1", ("$addr", serverAddr)) as string;
                        if (serverId is not null)
                        {
                            Exec("INSERT OR IGNORE INTO chunk_locations (chunk_id, server_id) VALUES ($c, $s)", ("$c", cs.ChunkId), ("$s", serverId));
                            Exec("UPDATE data_servers SET chunk_count = chunk_count + 1, free_bytes = MAX(0, free_bytes - $size) WHERE id = $s", ("$size", cs.Size), ("$s", serverId));
                        }
                    }
                }

                long prunedBytes = 0;
                if (c.KeepVersions > 0)
                {
                    prunedBytes = Convert.ToInt64(Scalar(
                        "SELECT COALESCE(SUM(size), 0) FROM file_versions WHERE item_id = $id AND version <= ($v - $keep)",
                        ("$id", upload.ItemId), ("$v", newVersion), ("$keep", c.KeepVersions)) ?? 0L);
                    Exec("DELETE FROM file_versions WHERE item_id = $id AND version <= ($v - $keep)", ("$id", upload.ItemId), ("$v", newVersion), ("$keep", c.KeepVersions));
                    Exec("DELETE FROM version_chunks WHERE item_id = $id AND version <= ($v - $keep)", ("$id", upload.ItemId), ("$v", newVersion), ("$keep", c.KeepVersions));
                    DeleteOrphanedChunks();
                }

                if (!string.IsNullOrEmpty(commitWsUserId))
                {
                    var delta = upload.Size - prunedBytes;
                    Exec("UPDATE workspaces SET used_bytes = MAX(0, used_bytes + $delta) WHERE user_id = $ws",
                        ("$delta", delta), ("$ws", commitWsUserId));
                }

                Exec("DELETE FROM uploads WHERE id = $id", ("$id", c.UploadId));
                break;
            case CommandAbortUpload c:
                Exec("DELETE FROM uploads WHERE id = $id", ("$id", c.UploadId));
                break;
            case RecordAudit c:
                Exec("INSERT INTO audit_log (time, user_id, action, target, allowed, details) VALUES ($time, $user, $action, $target, $allowed, $details)",
                    ("$time", Format(c.At)), ("$user", c.UserId), ("$action", c.Action),
                    ("$target", c.Target), ("$allowed", c.Allowed ? 1 : 0),
                    ("$details", c.Details is null ? DBNull.Value : c.Details));
                break;
            default:
                throw new InvalidOperationException($"Unsupported command {command.GetType().Name}.");
        }
        Exec("UPDATE applied_seq SET seq = $s WHERE id = 1", ("$s", seq));
        tx.Commit();
    }

    public ItemInfo? FindItemById(string itemId) => ReadItems($"SELECT {ItemColumns} FROM items WHERE id = $v", ("$v", itemId)).FirstOrDefault();

    public ItemInfo? FindItemByPath(string path)
    {
        var current = RootId;
        ItemInfo? item = null;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            item = ReadItems($"SELECT {ItemColumns} FROM items WHERE parent_id = $p AND name = $n", ("$p", current), ("$n", part)).FirstOrDefault();
            if (item is null) return null;
            current = item.Id;
        }
        return item;
    }

    public IReadOnlyList<ItemInfo> ListChildren(string folderId) =>
        ReadItems($"SELECT {ItemColumns} FROM items WHERE parent_id = $p ORDER BY name", ("$p", folderId));

    public IReadOnlyList<AuditEntry> ListAudit(DateTime? from, DateTime? to, string? userId, int limit)
    {
        using var cmd = Command("""
            SELECT seq, time, user_id, action, target, allowed, details FROM audit_log
            WHERE ($from IS NULL OR time >= $from) AND ($to IS NULL OR time <= $to)
              AND ($user IS NULL OR user_id = $user)
            ORDER BY seq DESC LIMIT $limit
            """,
            ("$from", from is null ? DBNull.Value : Format(from.Value)),
            ("$to", to is null ? DBNull.Value : Format(to.Value)),
            ("$user", userId is null ? DBNull.Value : userId), ("$limit", Math.Clamp(limit, 1, 1000)));
        using var reader = cmd.ExecuteReader();
        var entries = new List<AuditEntry>();
        while (reader.Read())
            entries.Add(new AuditEntry(reader.GetInt64(0), Parse(reader.GetString(1)), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetInt64(5) != 0,
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        return entries;
    }

    public UploadRecord? FindUpload(string uploadId)
    {
        using var cmd = Command("SELECT id, item_id, parent_id, name, created_by, size, base_version, chunk_size, chunks_json FROM uploads WHERE id = $id", ("$id", uploadId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;

        var id = r.GetString(0);
        var itemId = r.GetString(1);
        var parentId = r.GetString(2);
        var name = r.GetString(3);
        var createdBy = r.GetString(4);
        var size = r.GetInt64(5);
        var baseVersion = r.GetInt32(6);
        var chunkSize = r.GetInt32(7);
        var chunksJson = r.GetString(8);
        var chunks = JsonSerializer.Deserialize<List<PlannedChunk>>(chunksJson, FrameSerialization.JsonOptions) ?? new List<PlannedChunk>();

        return new UploadRecord(id, itemId, parentId, name, createdBy, size, baseVersion, chunkSize, new ValueList<PlannedChunk>(chunks));
    }

    public IReadOnlyList<ChunkRecord> GetVersionChunks(string itemId, int version)
    {
        using var cmd = Command("""
            SELECT vc.idx, c.id, c.size, c.sha256, ds.address
            FROM version_chunks vc
            JOIN chunks c ON vc.chunk_id = c.id
            LEFT JOIN chunk_locations cl ON c.id = cl.chunk_id
            LEFT JOIN data_servers ds ON cl.server_id = ds.id
            WHERE vc.item_id = $item AND vc.version = $v
            ORDER BY vc.idx, ds.address
            """, ("$item", itemId), ("$v", version));

        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, (string ChunkId, long Size, string Sha256, List<string> Servers)>();
        while (r.Read())
        {
            var idx = r.GetInt32(0);
            var chunkId = r.GetString(1);
            var size = r.GetInt64(2);
            var sha256 = r.GetString(3);
            var addr = r.IsDBNull(4) ? null : r.GetString(4);

            if (!map.TryGetValue(idx, out var entry))
            {
                entry = (chunkId, size, sha256, new List<string>());
                map[idx] = entry;
            }
            if (!string.IsNullOrEmpty(addr) && !entry.Servers.Contains(addr))
            {
                entry.Servers.Add(addr);
            }
        }

        var list = new List<ChunkRecord>(map.Count);
        foreach (var (idx, entry) in map.OrderBy(kv => kv.Key))
        {
            list.Add(new ChunkRecord(idx, entry.ChunkId, entry.Size, entry.Sha256, new ValueList<string>(entry.Servers)));
        }
        return list;
    }

    public IReadOnlyList<ChunkLocationRecord> GetVersionChunkLocations(string itemId, int version)
    {
        using var cmd = Command("""
            SELECT vc.idx, c.id, c.size, c.sha256, cl.server_id
            FROM version_chunks vc
            JOIN chunks c ON vc.chunk_id = c.id
            LEFT JOIN chunk_locations cl ON c.id = cl.chunk_id
            WHERE vc.item_id = $item AND vc.version = $v
            ORDER BY vc.idx, cl.server_id
            """, ("$item", itemId), ("$v", version));

        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, (string ChunkId, long Size, string Sha256, List<string> ServerIds)>();
        while (r.Read())
        {
            var idx = r.GetInt32(0);
            var chunkId = r.GetString(1);
            var size = r.GetInt64(2);
            var sha256 = r.GetString(3);
            var serverId = r.IsDBNull(4) ? null : r.GetString(4);

            if (!map.TryGetValue(idx, out var entry))
            {
                entry = (chunkId, size, sha256, new List<string>());
                map[idx] = entry;
            }
            if (!string.IsNullOrEmpty(serverId) && !entry.ServerIds.Contains(serverId, StringComparer.Ordinal))
            {
                entry.ServerIds.Add(serverId);
            }
        }

        var list = new List<ChunkLocationRecord>(map.Count);
        foreach (var (idx, entry) in map.OrderBy(kv => kv.Key))
        {
            list.Add(new ChunkLocationRecord(idx, entry.ChunkId, entry.Size, entry.Sha256, new ValueList<string>(entry.ServerIds)));
        }
        return list;
    }

    public IReadOnlyList<VersionInfo> ListVersions(string itemId)
    {
        using var cmd = Command("""
            SELECT fv.version, fv.size, fv.created_by, fv.created_at, COUNT(vc.chunk_id)
            FROM file_versions fv
            LEFT JOIN version_chunks vc ON fv.item_id = vc.item_id AND fv.version = vc.version
            WHERE fv.item_id = $item
            GROUP BY fv.item_id, fv.version
            ORDER BY fv.version DESC
            """, ("$item", itemId));

        using var r = cmd.ExecuteReader();
        var list = new List<VersionInfo>();
        while (r.Read())
        {
            var version = r.GetInt32(0);
            var size = r.GetInt64(1);
            var createdBy = r.GetString(2);
            var createdAt = Parse(r.GetString(3));
            var chunkCount = r.GetInt32(4);
            list.Add(new VersionInfo(version, size, createdBy, createdAt, chunkCount));
        }
        return list;
    }

    public UserCredentials? FindUserByName(string username) => ReadUser("username", username);

    public UserCredentials? FindUserById(string userId) => ReadUser("id", userId);

    public IReadOnlyList<UserInfo> ListUsers()
    {
        var list = new List<UserInfo>();
        using var cmd = Command("""
            SELECT u.id, u.username, u.disabled, COALESCE(w.used_bytes, 0), COALESCE(w.quota_limit_bytes, 0)
            FROM users u
            LEFT JOIN workspaces w ON w.user_id = u.id
            ORDER BY u.username
            """);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            var groups = new ValueList<string>();
            using var membership = Command("SELECT group_id FROM group_members WHERE user_id = $id ORDER BY group_id", ("$id", id));
            using var memberReader = membership.ExecuteReader();
            while (memberReader.Read()) groups.Add(memberReader.GetString(0));
            list.Add(new UserInfo(id, r.GetString(1), r.GetInt64(2) != 0, groups, r.GetInt64(3), r.GetInt64(4)));
        }
        return list;
    }

    public IReadOnlyList<GroupInfo> ListGroups()
    {
        var groups = new List<GroupInfo>();
        using var cmd = Command("SELECT id, name, organization_id FROM groups ORDER BY name");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            var members = new ValueList<string>();
            using var membership = Command("SELECT user_id FROM group_members WHERE group_id = $id ORDER BY user_id", ("$id", id));
            using var memberReader = membership.ExecuteReader();
            while (memberReader.Read()) members.Add(memberReader.GetString(0));
            groups.Add(new GroupInfo(id, r.GetString(1), members, r.IsDBNull(2) ? null : r.GetString(2)));
        }
        return groups;
    }

    public IReadOnlyList<OrganizationInfo> ListOrganizations()
    {
        var orgs = new List<OrganizationInfo>();
        using var cmd = Command("SELECT id, name, slug, root_item_id, created_at FROM organizations ORDER BY name");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            var slug = r.GetString(2);
            var members = new ValueList<string>();
            using var mCmd = Command("SELECT user_id FROM organization_members WHERE org_id = $id ORDER BY user_id", ("$id", id));
            using var mr = mCmd.ExecuteReader();
            while (mr.Read()) members.Add(mr.GetString(0));
            orgs.Add(new OrganizationInfo(id, r.GetString(1), slug, $"/orgs/{slug}", members, Parse(r.GetString(4))));
        }
        return orgs;
    }

    public OrganizationInfo? FindOrganizationById(string organizationId) =>
        ListOrganizations().FirstOrDefault(o => string.Equals(o.Id, organizationId, StringComparison.Ordinal));

    public OrganizationInfo? FindOrganizationBySlug(string slug) =>
        ListOrganizations().FirstOrDefault(o => string.Equals(o.Slug, slug, StringComparison.OrdinalIgnoreCase));

    private void ApplyCreateOrganization(CreateOrganization c)
    {
        var at = Format(c.At);
        var orgsRootId = Scalar("SELECT id FROM items WHERE parent_id = $p AND name = $n", ("$p", RootId), ("$n", "orgs")) as string;
        if (orgsRootId is null)
        {
            orgsRootId = OrgsRootId;
            var rootOwnerId = Scalar("SELECT owner_id FROM items WHERE id = $id", ("$id", RootId)) as string ?? BootstrapUserId;
            Exec("INSERT INTO items (id, parent_id, name, kind, owner_id, current_version, size, modified_at) VALUES ($id, $p, 'orgs', 'Folder', $owner, 0, 0, $at)",
                ("$id", orgsRootId), ("$p", RootId), ("$owner", rootOwnerId), ("$at", at));
        }
        var rootItemId = c.RootItemId;
        Exec("INSERT INTO items (id, parent_id, name, kind, owner_id, current_version, size, modified_at) VALUES ($id, $p, $slug, 'Folder', $owner, 0, 0, $at)",
            ("$id", rootItemId), ("$p", orgsRootId), ("$slug", c.Slug), ("$owner", c.OwnerUserId), ("$at", at));
        Exec("INSERT OR REPLACE INTO organizations (id, name, slug, root_item_id, created_at) VALUES ($id, $name, $slug, $root, $at)",
            ("$id", c.OrganizationId), ("$name", c.Name), ("$slug", c.Slug), ("$root", rootItemId), ("$at", at));
        Exec("INSERT OR IGNORE INTO organization_members (org_id, user_id) VALUES ($o, $u)",
            ("$o", c.OrganizationId), ("$u", c.OwnerUserId));
        Exec(
            "INSERT OR IGNORE INTO grants (id, role_id, subject_type, subject_id, item_id) " +
            "SELECT $gid, $role, 'User', $u, $root WHERE EXISTS (SELECT 1 FROM roles WHERE id = $role)",
            ("$gid", "g-org-admin-" + c.OrganizationId + "-" + c.OwnerUserId),
            ("$role", BuiltInRoles.OrgAdminId), ("$u", c.OwnerUserId), ("$root", rootItemId));
    }

    private CommandResult? ValidateSetWorkspaceQuota(SetWorkspaceQuota c)
    {
        if (string.IsNullOrWhiteSpace(c.UserId))
            return CommandResult.Fail(ErrorCode.BadRequest, "UserId is required.");
        if (c.QuotaLimitBytes < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "QuotaLimitBytes cannot be negative.");
        if (c.UserId != "__default__" && Scalar("SELECT 1 FROM workspaces WHERE user_id = $u", ("$u", c.UserId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Workspace not found for user.");
        return null;
    }

    private void ApplySetWorkspaceQuota(SetWorkspaceQuota c)
    {
        Exec("CREATE TABLE IF NOT EXISTS system_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        if (c.UserId == "__default__")
        {
            Exec("INSERT OR REPLACE INTO system_settings (key, value) VALUES ('default_workspace_quota_bytes', $v)",
                ("$v", c.QuotaLimitBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return;
        }
        Exec("UPDATE workspaces SET quota_limit_bytes = $q WHERE user_id = $u",
            ("$q", c.QuotaLimitBytes), ("$u", c.UserId));
    }

    private long GetConfiguredDefaultQuotaBytes()
    {
        try
        {
            var raw = Scalar("SELECT value FROM system_settings WHERE key = 'default_workspace_quota_bytes'") as string;
            if (long.TryParse(raw, out var parsed) && parsed >= 0) return parsed;
        }
        catch { }
        return DefaultWorkspaceQuotaBytes;
    }

    private CommandResult? ValidateOrganization(CreateOrganization c)
    {
        if (string.IsNullOrWhiteSpace(c.OrganizationId) || string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Slug) || string.IsNullOrWhiteSpace(c.RootItemId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid organization fields.");
        if (!NamespacePath.IsValidSegment(c.Slug) || c.Slug != c.Slug.ToLowerInvariant())
            return CommandResult.Fail(ErrorCode.BadRequest, "Organization slug must be a valid lowercase path segment.");
        if (Scalar("SELECT 1 FROM organizations WHERE id = $id OR slug = $slug", ("$id", c.OrganizationId), ("$slug", c.Slug)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, "Organization already exists.");
        var orgsRootId = Scalar("SELECT id FROM items WHERE parent_id = $p AND name = 'orgs'", ("$p", RootId)) as string;
        if (orgsRootId is not null &&
            Scalar("SELECT 1 FROM items WHERE parent_id = $p AND name = $slug", ("$p", orgsRootId), ("$slug", c.Slug)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, $"Folder '/orgs/{c.Slug}' already exists.");
        return null;
    }

    private CommandResult? ValidateDeleteOrganization(DeleteOrganization c)
    {
        if (string.IsNullOrWhiteSpace(c.OrganizationId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid organization id.");
        if (Scalar("SELECT 1 FROM organizations WHERE id = $id", ("$id", c.OrganizationId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Organization not found.");
        return null;
    }

    private CommandResult? ValidateOrganizationMember(SetOrganizationMember c)
    {
        if (string.IsNullOrWhiteSpace(c.OrganizationId) || string.IsNullOrWhiteSpace(c.UserId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid organization or user id.");
        if (Scalar("SELECT 1 FROM organizations WHERE id = $id", ("$id", c.OrganizationId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Organization not found.");
        if (Scalar("SELECT 1 FROM users WHERE id = $id", ("$id", c.UserId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "User not found.");
        return null;
    }

    public SessionRecord? FindSession(string token)
    {
        using var cmd = Command("SELECT token, user_id, expires_at FROM sessions WHERE token = $token", ("$token", token));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new SessionRecord(r.GetString(0), r.GetString(1), Parse(r.GetString(2))) : null;
    }

    public IReadOnlyList<RoleInfo> ListRoles()
    {
        var roles = new List<RoleInfo>();
        using var cmd = Command("SELECT id, name, scope FROM roles ORDER BY name");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            var permissions = new List<string>();
            using var permissionCmd = Command("SELECT permission FROM role_permissions WHERE role_id = $id ORDER BY permission", ("$id", id));
            using var permissionReader = permissionCmd.ExecuteReader();
            while (permissionReader.Read()) permissions.Add(permissionReader.GetString(0));
            var builtIn = id is BuiltInRoles.AdminId or BuiltInRoles.AuditorId or BuiltInRoles.IamAdminId or BuiltInRoles.InfraAdminId or BuiltInRoles.OrgAdminId or BuiltInRoles.OrgMemberId or BuiltInRoles.OwnerId or BuiltInRoles.EditorId or BuiltInRoles.ViewerId;
            roles.Add(new RoleInfo(id, r.GetString(1), Enum.Parse<RoleScope>(r.GetString(2)), builtIn, new ValueList<string>(permissions)));
        }
        return roles;
    }

    public IReadOnlyList<GrantInfo> ListGrants(string? itemId, string? subjectId, bool systemOnly)
    {
        var grants = new List<GrantInfo>();
        var sql = "SELECT id, role_id, subject_type, subject_id, item_id FROM grants WHERE 1 = 1";
        if (systemOnly) sql += " AND item_id IS NULL";
        else if (itemId is not null) sql += " AND item_id = $item";
        if (subjectId is not null) sql += " AND subject_id = $subject";
        using var cmd = Command(sql, ("$item", (object?)itemId ?? DBNull.Value), ("$subject", (object?)subjectId ?? DBNull.Value));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var grantItemId = r.IsDBNull(4) ? null : r.GetString(4);
            var path = grantItemId is null ? null : FindItemById(grantItemId)?.Path;
            grants.Add(new GrantInfo(r.GetString(0), r.GetString(1), Enum.Parse<SubjectType>(r.GetString(2)), r.GetString(3), path, grantItemId));
        }
        return grants;
    }

    public IReadOnlyList<string> GetUnknownChunkIds(IEnumerable<string> chunkIds)
    {
        var unknown = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inFlight = GetInFlightUploadChunkIds();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM chunks WHERE id = $id";
        var idParam = cmd.Parameters.Add("$id", SqliteType.Text);

        foreach (var chunkId in chunkIds)
        {
            if (string.IsNullOrWhiteSpace(chunkId) || !seen.Add(chunkId)) continue;
            if (inFlight.Contains(chunkId)) continue;
            idParam.Value = chunkId;
            if (cmd.ExecuteScalar() is null)
            {
                unknown.Add(chunkId);
            }
        }
        return unknown;
    }

    public IReadOnlyList<string> GetExcessReplicaChunkIds(string nodeId, IEnumerable<string> chunkIds, int replicationFactor)
    {
        var excess = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inFlight = GetInFlightUploadChunkIds();
        foreach (var chunkId in chunkIds)
        {
            if (string.IsNullOrWhiteSpace(chunkId) || !seen.Add(chunkId) || inFlight.Contains(chunkId)) continue;
            if (CanRemoveReplica(nodeId, chunkId, replicationFactor)) excess.Add(chunkId);
        }
        return excess;
    }

    public IReadOnlyList<RepairCandidateChunk> GetUnderReplicatedChunks(int replicationFactor)
    {
        if (replicationFactor <= 1)
        {
            return Array.Empty<RepairCandidateChunk>();
        }

        using var cmd = Command("""
            SELECT c.id, c.size, c.sha256, cl.server_id, ds.status
            FROM chunks c
            LEFT JOIN chunk_locations cl ON c.id = cl.chunk_id
            LEFT JOIN data_servers ds ON cl.server_id = ds.id
            ORDER BY c.id, cl.server_id
            """);

        using var reader = cmd.ExecuteReader();
        var map = new Dictionary<string, (long Size, string Sha256, List<string> AliveIds, List<string> AllIds)>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var chunkId = reader.GetString(0);
            var size = reader.GetInt64(1);
            var sha256 = reader.GetString(2);
            var serverId = reader.IsDBNull(3) ? null : reader.GetString(3);
            var status = reader.IsDBNull(4) ? null : reader.GetString(4);

            if (!map.TryGetValue(chunkId, out var entry))
            {
                entry = (size, sha256, new List<string>(), new List<string>());
                map[chunkId] = entry;
            }

            if (!string.IsNullOrEmpty(serverId))
            {
                if (!entry.AllIds.Contains(serverId, StringComparer.Ordinal))
                {
                    entry.AllIds.Add(serverId);
                }

                if (string.Equals(status, nameof(DataServerStatus.Alive), StringComparison.OrdinalIgnoreCase) &&
                    !entry.AliveIds.Contains(serverId, StringComparer.Ordinal))
                {
                    entry.AliveIds.Add(serverId);
                }
            }
        }

        return map
            .Where(kv => kv.Value.AliveIds.Count >= 1 && kv.Value.AliveIds.Count < replicationFactor)
            .OrderBy(kv => kv.Value.AliveIds.Count)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new RepairCandidateChunk(
                kv.Key,
                kv.Value.Size,
                kv.Value.Sha256,
                kv.Value.AliveIds,
                kv.Value.AllIds))
            .ToList();
    }

    public bool CanDeleteUnassignedReplica(string nodeId, string chunkId, int replicationFactor) =>
        !GetInFlightUploadChunkIds().Contains(chunkId) &&
        Scalar("SELECT 1 FROM chunk_locations WHERE chunk_id = $chunk AND server_id = $server",
            ("$chunk", chunkId), ("$server", nodeId)) is null &&
        CanRemoveReplica(nodeId, chunkId, replicationFactor);

    private bool CanRemoveReplica(string nodeId, string chunkId, int replicationFactor)
    {
        if (replicationFactor < 1 ||
            Scalar("SELECT 1 FROM chunks WHERE id = $chunk", ("$chunk", chunkId)) is null)
            return false;

        var otherLiveReplicas = (long)Scalar("""
            SELECT COUNT(*) FROM chunk_locations cl
            JOIN data_servers ds ON ds.id = cl.server_id
            WHERE cl.chunk_id = $chunk AND cl.server_id != $server AND ds.status = 'Alive'
            """, ("$chunk", chunkId), ("$server", nodeId))!;
        return otherLiveReplicas >= replicationFactor;
    }

    public bool IsChunkLive(string chunkId) =>
        Scalar("SELECT 1 FROM chunks WHERE id = $id", ("$id", chunkId)) is not null ||
        GetInFlightUploadChunkIds().Contains(chunkId);

    public bool IsReplicaLive(string serverAddress, string chunkId)
    {
        if (GetInFlightUploadChunkIds().Contains(chunkId))
        {
            return true;
        }

        return Scalar(
            """
            SELECT 1
            FROM chunk_locations cl
            JOIN data_servers ds ON ds.id = cl.server_id
            WHERE cl.chunk_id = $chunk AND LOWER(ds.address) = LOWER($address)
            LIMIT 1
            """,
            ("$chunk", chunkId),
            ("$address", serverAddress)) is not null;
    }

    public IReadOnlyList<string> GetMissingChunkIdsForNode(string nodeId, IEnumerable<string> reportedChunkIds)
    {
        var reported = new HashSet<string>(reportedChunkIds, StringComparer.Ordinal);
        var inFlight = GetInFlightUploadChunkIds();
        var missing = new List<string>();

        using var cmd = Command("SELECT chunk_id FROM chunk_locations WHERE server_id = $server", ("$server", nodeId));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var chunkId = r.GetString(0);
            if (!reported.Contains(chunkId) && !inFlight.Contains(chunkId))
            {
                missing.Add(chunkId);
            }
        }

        return missing;
    }

    public IReadOnlyDictionary<string, long> GetInFlightReservedBytesByServer()
    {
        var reserved = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var cmd = Command("SELECT size, chunk_size, chunks_json FROM uploads");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var totalSize = r.GetInt64(0);
            var chunkSize = r.GetInt32(1);
            var chunksJson = r.GetString(2);
            if (totalSize <= 0 || chunkSize <= 0) continue;
            var chunks = JsonSerializer.Deserialize<List<PlannedChunk>>(chunksJson, FrameSerialization.JsonOptions);
            if (chunks is null) continue;
            foreach (var chunk in chunks)
            {
                var remaining = totalSize - (long)chunk.Index * chunkSize;
                var chunkBytes = Math.Min((long)chunkSize, remaining);
                if (chunkBytes <= 0 || chunk.Servers is null) continue;
                foreach (var server in chunk.Servers)
                {
                    if (string.IsNullOrWhiteSpace(server)) continue;
                    reserved[server] = reserved.GetValueOrDefault(server, 0L) + chunkBytes;
                }
            }
        }

        return reserved;
    }

    private HashSet<string> GetInFlightUploadChunkIds()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = Command("SELECT chunks_json FROM uploads");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var chunksJson = r.GetString(0);
            var chunks = JsonSerializer.Deserialize<List<PlannedChunk>>(chunksJson, FrameSerialization.JsonOptions);
            if (chunks is null) continue;
            foreach (var chunk in chunks)
            {
                if (!string.IsNullOrWhiteSpace(chunk.ChunkId))
                {
                    set.Add(chunk.ChunkId);
                }
            }
        }
        return set;
    }

    public IReadOnlyList<UploadRecord> ListExpiredUploads(DateTime cutoffUtc)
    {
        var utcCutoff = cutoffUtc.ToUniversalTime();
        using var cmd = Command("SELECT id, item_id, parent_id, name, created_by, size, base_version, chunk_size, chunks_json, created_at FROM uploads");
        using var r = cmd.ExecuteReader();
        var list = new List<UploadRecord>();
        while (r.Read())
        {
            var createdAt = Parse(r.GetString(9));
            if (createdAt > utcCutoff) continue;

            var id = r.GetString(0);
            var itemId = r.GetString(1);
            var parentId = r.GetString(2);
            var name = r.GetString(3);
            var createdBy = r.GetString(4);
            var size = r.GetInt64(5);
            var baseVersion = r.GetInt32(6);
            var chunkSize = r.GetInt32(7);
            var chunksJson = r.GetString(8);
            var chunks = JsonSerializer.Deserialize<List<PlannedChunk>>(chunksJson, FrameSerialization.JsonOptions) ?? new List<PlannedChunk>();
            list.Add(new UploadRecord(id, itemId, parentId, name, createdBy, size, baseVersion, chunkSize, new ValueList<PlannedChunk>(chunks)));
        }
        return list;
    }

    public int MarkDeadServers(DateTime cutoff)
    {
        var utcCutoff = cutoff.ToUniversalTime();
        var deadIds = new List<string>();
        using (var selectCmd = Command("SELECT id, last_heartbeat FROM data_servers WHERE status = 'Alive'"))
        using (var reader = selectCmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var lastHeartbeat = Parse(reader.GetString(1));
                if (lastHeartbeat < utcCutoff)
                {
                    deadIds.Add(id);
                }
            }
        }

        if (deadIds.Count == 0) return 0;

        using var tx = _db.BeginTransaction();
        using var updateCmd = _db.CreateCommand();
        updateCmd.Transaction = tx;
        updateCmd.CommandText = "UPDATE data_servers SET status = 'Dead' WHERE id = $id";
        var idParam = updateCmd.Parameters.Add("$id", SqliteType.Text);

        var count = 0;
        foreach (var id in deadIds)
        {
            idParam.Value = id;
            count += updateCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return count;
    }

    public IReadOnlyList<DataServerInfo> ListDataServers()
    {
        using var cmd = Command("SELECT id, address, status, capacity_bytes, free_bytes, chunk_count, last_heartbeat FROM data_servers ORDER BY id");
        using var reader = cmd.ExecuteReader();
        var list = new List<DataServerInfo>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var addr = reader.GetString(1);
            var statusStr = reader.GetString(2);
            var status = Enum.TryParse<DataServerStatus>(statusStr, true, out var parsedStatus)
                ? parsedStatus
                : DataServerStatus.Dead;
            var capacity = reader.GetInt64(3);
            var free = reader.GetInt64(4);
            var chunks = reader.GetInt32(5);
            var lastHeartbeat = DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            list.Add(new DataServerInfo(id, addr, status, capacity, free, chunks, lastHeartbeat));
        }
        return list;
    }

    public DataServerInfo? FindDataServerById(string nodeId)
    {
        using var cmd = Command("SELECT id, address, status, capacity_bytes, free_bytes, chunk_count, last_heartbeat FROM data_servers WHERE id = $id", ("$id", nodeId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var id = reader.GetString(0);
        var addr = reader.GetString(1);
        var statusStr = reader.GetString(2);
        var status = Enum.TryParse<DataServerStatus>(statusStr, true, out var parsedStatus)
            ? parsedStatus
            : DataServerStatus.Dead;
        var capacity = reader.GetInt64(3);
        var free = reader.GetInt64(4);
        var chunks = reader.GetInt32(5);
        var lastHeartbeat = DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        return new DataServerInfo(id, addr, status, capacity, free, chunks, lastHeartbeat);
    }

    public WorkspaceRecord? FindWorkspaceByUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        using var cmd = Command(
            "SELECT user_id, root_item_id, home_path, quota_limit_bytes, used_bytes FROM workspaces WHERE user_id = $u",
            ("$u", userId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new WorkspaceRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4));
    }

    public WorkspaceRecord? FindWorkspaceByItemId(string itemId)
    {
        var ownerUserId = FindWorkspaceOwnerUserIdForItemOrParent(itemId);
        return string.IsNullOrEmpty(ownerUserId) ? null : FindWorkspaceByUserId(ownerUserId);
    }

    public long GetWorkspacePendingBytes(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return 0L;
        return Convert.ToInt64(Scalar(
            "SELECT COALESCE(SUM(size), 0) FROM uploads WHERE workspace_user_id = $u",
            ("$u", userId)) ?? 0L);
    }

    private string? FindWorkspaceOwnerUserIdForItemOrParent(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || itemId == RootId) return null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = itemId;
        while (!string.IsNullOrEmpty(current) && current != RootId && visited.Add(current))
        {
            var wsUserId = Scalar("SELECT user_id FROM workspaces WHERE root_item_id = $id", ("$id", current)) as string;
            if (!string.IsNullOrEmpty(wsUserId))
            {
                return wsUserId;
            }
            current = Scalar("SELECT parent_id FROM items WHERE id = $id", ("$id", current)) as string;
        }
        return null;
    }

    private long ComputeSubtreeVersionBytes(string itemId)
    {
        return Convert.ToInt64(Scalar(
            """
            WITH RECURSIVE subtree(id) AS (
                SELECT id FROM items WHERE id = $id
                UNION ALL
                SELECT i.id FROM items i JOIN subtree s ON i.parent_id = s.id
            )
            SELECT COALESCE(SUM(fv.size), 0)
            FROM file_versions fv
            WHERE fv.item_id IN (SELECT id FROM subtree);
            """,
            ("$id", itemId)) ?? 0L);
    }

    private void ProvisionWorkspaceForUser(CreateUser c)
    {
        if (string.Equals(c.UserId, BootstrapUserId, StringComparison.Ordinal))
        {
            return;
        }

        var homeId = Scalar("SELECT id FROM items WHERE parent_id = $r AND name = $n",
            ("$r", RootId), ("$n", HomeFolderName)) as string;
        if (homeId is null)
        {
            homeId = HomeRootId;
            var homeOwner = (Scalar("SELECT id FROM users WHERE id = $adm", ("$adm", BootstrapUserId)) as string) ?? c.UserId;
            Exec(
                "INSERT INTO items (id, parent_id, name, kind, owner_id, current_version, size, modified_at) VALUES ($id, $p, $n, 'Folder', $o, 0, 0, $t)",
                ("$id", homeId), ("$p", RootId), ("$n", HomeFolderName), ("$o", homeOwner), ("$t", Format(c.At)));
        }

        var wsItemId = "ws-" + c.UserId;
        var homePath = "/" + HomeFolderName + "/" + c.Username;
        Exec(
            "INSERT INTO items (id, parent_id, name, kind, owner_id, current_version, size, modified_at) VALUES ($id, $p, $n, 'Folder', $o, 0, 0, $t)",
            ("$id", wsItemId), ("$p", homeId), ("$n", c.Username), ("$o", c.UserId), ("$t", Format(c.At)));
        Exec(
            "INSERT INTO grants (id, role_id, subject_type, subject_id, item_id) " +
            "SELECT $grant, $role, 'User', $owner, $item " +
            "WHERE EXISTS (SELECT 1 FROM roles WHERE id = $role) " +
            "AND EXISTS (SELECT 1 FROM users WHERE id = $owner)",
            ("$grant", "g-owner-ws-" + c.UserId), ("$role", BuiltInRoles.OwnerId),
            ("$owner", c.UserId), ("$item", wsItemId));
        Exec(
            "INSERT INTO workspaces (user_id, root_item_id, home_path, quota_limit_bytes, used_bytes) VALUES ($u, $item, $path, $quota, 0)",
            ("$u", c.UserId), ("$item", wsItemId), ("$path", homePath), ("$quota", GetConfiguredDefaultQuotaBytes()));
    }

    public void Dispose() => _db.Dispose();

    private CommandResult? ValidateFolder(CreateFolder c)
    {
        if (string.IsNullOrWhiteSpace(c.ItemId) || c.ItemId == RootId)
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid item id.");
        if (string.IsNullOrWhiteSpace(c.ParentId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid parent id.");
        if (string.IsNullOrWhiteSpace(c.OwnerId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid owner id.");
        if (!NamespacePath.IsValidSegment(c.Name))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid folder name.");
        if (c.ParentId != RootId)
        {
            var kind = Scalar("SELECT kind FROM items WHERE id = $v", ("$v", c.ParentId)) as string;
            if (kind is null) return CommandResult.Fail(ErrorCode.NotFound, $"Parent '{c.ParentId}' not found.");
            if (kind != nameof(ItemKind.Folder)) return CommandResult.Fail(ErrorCode.BadRequest, "Parent is not a folder.");
        }
        if (Scalar("SELECT 1 FROM items WHERE (parent_id = $p AND name = $n) OR id = $i", ("$p", c.ParentId), ("$n", c.Name), ("$i", c.ItemId)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, $"'{c.Name}' already exists.");
        if (Scalar("SELECT 1 FROM roles WHERE id = $id", ("$id", BuiltInRoles.OwnerId)) is not null &&
            Scalar("SELECT 1 FROM users WHERE id = $id", ("$id", c.OwnerId)) is not null &&
            Scalar("SELECT 1 FROM grants WHERE id = $id", ("$id", "g-owner-" + c.ItemId)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, "Owner grant id already exists.");
        return null;
    }

    private CommandResult? ValidateGroup(CreateGroup c)
    {
        if (c.OrganizationId is not null && Scalar("SELECT 1 FROM organizations WHERE id = $id", ("$id", c.OrganizationId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Organization not found.");
        if (string.IsNullOrWhiteSpace(c.GroupId) || string.IsNullOrWhiteSpace(c.Name))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid group.");
        return Scalar("SELECT 1 FROM groups WHERE id = $id OR (name = $name AND organization_id IS $org)",
            ("$id", c.GroupId), ("$name", c.Name), ("$org", (object?)c.OrganizationId ?? DBNull.Value)) is not null
            ? CommandResult.Fail(ErrorCode.AlreadyExists, "Group already exists.") : null;
    }

    private CommandResult? ValidateDeleteGroup(DeleteGroup c)
    {
        if (string.IsNullOrWhiteSpace(c.GroupId))
            return CommandResult.Fail(ErrorCode.BadRequest, "GroupId is required.");
        return Scalar("SELECT 1 FROM groups WHERE id = $id", ("$id", c.GroupId)) is null
            ? CommandResult.Fail(ErrorCode.NotFound, "Group not found.") : null;
    }

    private CommandResult? ValidateGroupMember(SetGroupMember c)
    {
        if (string.IsNullOrWhiteSpace(c.GroupId) || string.IsNullOrWhiteSpace(c.UserId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid group or user id.");
        if (Scalar("SELECT 1 FROM groups WHERE id = $id", ("$id", c.GroupId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Group not found.");
        return Scalar("SELECT 1 FROM users WHERE id = $id", ("$id", c.UserId)) is null
            ? CommandResult.Fail(ErrorCode.NotFound, "User not found.") : null;
    }

    private CommandResult? ValidateRename(RenameItem c)
    {
        if (string.IsNullOrWhiteSpace(c.ItemId) || c.ItemId == RootId)
            return CommandResult.Fail(ErrorCode.BadRequest, "Cannot rename root.");
        if (c.ItemId == HomeRootId || c.ItemId == OrgsRootId || Scalar("SELECT 1 FROM workspaces WHERE root_item_id = $id", ("$id", c.ItemId)) is not null || Scalar("SELECT 1 FROM organizations WHERE root_item_id = $id", ("$id", c.ItemId)) is not null)
            return CommandResult.Fail(ErrorCode.Forbidden, "Cannot rename system or workspace root folder.");
        if (!NamespacePath.IsValidSegment(c.NewName))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid item name.");
        var parentId = Scalar("SELECT parent_id FROM items WHERE id = $v", ("$v", c.ItemId)) as string;
        if (parentId is null)
            return CommandResult.Fail(ErrorCode.NotFound, $"Item '{c.ItemId}' not found.");
        if (HasSiblingWithName(parentId, c.NewName, c.ItemId))
            return CommandResult.Fail(ErrorCode.AlreadyExists, $"'{c.NewName}' already exists.");
        return null;
    }

    private CommandResult? ValidateMove(MoveItem c)
    {
        if (string.IsNullOrWhiteSpace(c.ItemId) || c.ItemId == RootId)
            return CommandResult.Fail(ErrorCode.BadRequest, "Cannot move root.");
        if (c.ItemId == HomeRootId || c.ItemId == OrgsRootId || Scalar("SELECT 1 FROM workspaces WHERE root_item_id = $id", ("$id", c.ItemId)) is not null || Scalar("SELECT 1 FROM organizations WHERE root_item_id = $id", ("$id", c.ItemId)) is not null)
            return CommandResult.Fail(ErrorCode.Forbidden, "Cannot move system or workspace root folder.");
        if (string.IsNullOrWhiteSpace(c.NewParentId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid destination folder.");

        var name = Scalar("SELECT name FROM items WHERE id = $v", ("$v", c.ItemId)) as string;
        if (name is null)
            return CommandResult.Fail(ErrorCode.NotFound, $"Item '{c.ItemId}' not found.");

        if (c.NewParentId != RootId)
        {
            var destKind = Scalar("SELECT kind FROM items WHERE id = $v", ("$v", c.NewParentId)) as string;
            if (destKind is null)
                return CommandResult.Fail(ErrorCode.NotFound, $"Destination '{c.NewParentId}' not found.");
            if (destKind != nameof(ItemKind.Folder))
                return CommandResult.Fail(ErrorCode.BadRequest, "Destination is not a folder.");
        }

        if (IsAncestorOrSelf(c.ItemId, c.NewParentId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Cannot move a folder into itself or its descendant.");

        if (HasSiblingWithName(c.NewParentId, name, c.ItemId))
            return CommandResult.Fail(ErrorCode.AlreadyExists, $"'{name}' already exists in destination.");

        var srcWs = FindWorkspaceOwnerUserIdForItemOrParent(c.ItemId);
        var dstWs = FindWorkspaceOwnerUserIdForItemOrParent(c.NewParentId);
        if (!string.IsNullOrEmpty(dstWs) && !string.Equals(srcWs, dstWs, StringComparison.Ordinal))
        {
            var movedBytes = ComputeSubtreeVersionBytes(c.ItemId);
            var ws = FindWorkspaceByUserId(dstWs);
            if (ws is not null)
            {
                var pending = GetWorkspacePendingBytes(dstWs);
                if (ws.QuotaLimitBytes - ws.UsedBytes - pending < movedBytes)
                    return CommandResult.Fail(ErrorCode.QuotaExceeded, $"Destination workspace quota ({ws.QuotaLimitBytes} bytes) exceeded.");
            }
        }
        return null;
    }

    private CommandResult? ValidateDelete(DeleteItem c)
    {
        if (string.IsNullOrWhiteSpace(c.ItemId) || c.ItemId == RootId)
            return CommandResult.Fail(ErrorCode.BadRequest, "Cannot delete root.");
        if (c.ItemId == HomeRootId || c.ItemId == OrgsRootId || Scalar("SELECT 1 FROM workspaces WHERE root_item_id = $id", ("$id", c.ItemId)) is not null || Scalar("SELECT 1 FROM organizations WHERE root_item_id = $id", ("$id", c.ItemId)) is not null)
            return CommandResult.Fail(ErrorCode.Forbidden, "Cannot delete system or workspace root folder.");
        if (Scalar("SELECT 1 FROM items WHERE id = $v", ("$v", c.ItemId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, $"Item '{c.ItemId}' not found.");
        return null;
    }

    private bool HasSiblingWithName(string parentId, string name, string excludeItemId) =>
        Scalar(
            "SELECT 1 FROM items WHERE parent_id = $p AND name = $n AND id <> $id",
            ("$p", parentId),
            ("$n", name),
            ("$id", excludeItemId)) is not null;

    private bool IsAncestorOrSelf(string candidateAncestorId, string nodeId)
    {
        if (candidateAncestorId == nodeId)
        {
            return true;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = nodeId;
        while (current != RootId && visited.Add(current))
        {
            var parentId = Scalar("SELECT parent_id FROM items WHERE id = $v", ("$v", current)) as string;
            if (parentId is null)
            {
                return false;
            }
            if (parentId == candidateAncestorId)
            {
                return true;
            }
            current = parentId;
        }

        return false;
    }

    private void DeleteSubtree(string itemId)
    {
        var wsUserId = FindWorkspaceOwnerUserIdForItemOrParent(itemId);
        var deletedBytes = !string.IsNullOrEmpty(wsUserId) ? ComputeSubtreeVersionBytes(itemId) : 0L;

        DeleteFromSubtreeTable("DELETE FROM grants WHERE item_id IN (SELECT id FROM subtree);", itemId);
        DeleteFromSubtreeTable("DELETE FROM uploads WHERE item_id IN (SELECT id FROM subtree);", itemId);
        DeleteFromSubtreeTable("DELETE FROM items WHERE id IN (SELECT id FROM subtree);", itemId);
        DeleteOrphanedChunks();

        if (!string.IsNullOrEmpty(wsUserId) && deletedBytes > 0)
        {
            Exec("UPDATE workspaces SET used_bytes = MAX(0, used_bytes - $d) WHERE user_id = $u",
                ("$d", deletedBytes), ("$u", wsUserId));
        }
    }

    private void DeleteOrphanedChunks() =>
        Exec("DELETE FROM chunks WHERE id NOT IN (SELECT DISTINCT chunk_id FROM version_chunks)");

    private void DeleteFromSubtreeTable(string sqlDeleteStatement, string itemId) =>
        Exec(
            $"""
            WITH RECURSIVE subtree(id) AS (
                SELECT id FROM items WHERE id = $id
                UNION ALL
                SELECT i.id FROM items i JOIN subtree s ON i.parent_id = s.id
            )
            {sqlDeleteStatement}
            """,
            ("$id", itemId));

    private CommandResult? ValidateSession(CreateSession c)
    {
        if (string.IsNullOrWhiteSpace(c.SessionToken) || c.ExpiresAt <= c.At)
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid session token or expiry.");
        if (Scalar("SELECT 1 FROM sessions WHERE token = $token", ("$token", c.SessionToken)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, "Session already exists.");
        var disabled = Scalar("SELECT disabled FROM users WHERE id = $id", ("$id", c.UserId));
        return disabled is null ? CommandResult.Fail(ErrorCode.NotFound, "User not found.")
            : (long)disabled != 0 ? CommandResult.Fail(ErrorCode.Unauthorized, "User is disabled.") : null;
    }

    private CommandResult? ValidateResetPassword(CommandResetPassword c)
    {
        if (string.IsNullOrWhiteSpace(c.UserId) || string.IsNullOrWhiteSpace(c.PasswordHash) || string.IsNullOrWhiteSpace(c.Salt))
            return CommandResult.Fail(ErrorCode.BadRequest, "User id, password hash and salt are required.");
        return Scalar("SELECT 1 FROM users WHERE id = $id", ("$id", c.UserId)) is null
            ? CommandResult.Fail(ErrorCode.NotFound, "User not found.") : null;
    }

    private CommandResult? ValidateCreateUser(CreateUser c)
    {
        if (string.IsNullOrWhiteSpace(c.UserId) || string.IsNullOrWhiteSpace(c.Username) ||
            string.IsNullOrWhiteSpace(c.PasswordHash) || string.IsNullOrWhiteSpace(c.Salt))
            return CommandResult.Fail(ErrorCode.BadRequest, "User id, username, password hash and salt are required.");
        if (!NamespacePath.IsValidSegment(c.Username))
            return CommandResult.Fail(ErrorCode.BadRequest, $"Username '{c.Username}' is not a valid workspace folder name.");
        if (Scalar("SELECT 1 FROM users WHERE username = $name OR id = $id", ("$name", c.Username), ("$id", c.UserId)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, $"User '{c.Username}' already exists.");
        if (!string.Equals(c.UserId, BootstrapUserId, StringComparison.Ordinal))
        {
            var existingHomeKind = Scalar("SELECT kind FROM items WHERE parent_id = $r AND name = $n",
                ("$r", RootId), ("$n", HomeFolderName)) as string;
            if (existingHomeKind is not null && existingHomeKind != nameof(ItemKind.Folder))
                return CommandResult.Fail(ErrorCode.Conflict, "'/home' already exists as a non-folder item.");

            var homeId = Scalar("SELECT id FROM items WHERE parent_id = $r AND name = $n",
                ("$r", RootId), ("$n", HomeFolderName)) as string;
            if (homeId is not null &&
                Scalar("SELECT 1 FROM items WHERE parent_id = $p AND name = $n", ("$p", homeId), ("$n", c.Username)) is not null)
                return CommandResult.Fail(ErrorCode.AlreadyExists, $"Workspace '/home/{c.Username}' already exists.");

            var wsItemId = "ws-" + c.UserId;
            if (Scalar("SELECT 1 FROM items WHERE id = $id", ("$id", wsItemId)) is not null)
                return CommandResult.Fail(ErrorCode.AlreadyExists, $"Workspace item '{wsItemId}' already exists.");
        }
        return null;
    }

    private CommandResult? ValidateSetUserDisabled(SetUserDisabled c)
    {
        if (string.IsNullOrWhiteSpace(c.UserId))
            return CommandResult.Fail(ErrorCode.BadRequest, "UserId is required.");
        return Scalar("SELECT 1 FROM users WHERE id = $id", ("$id", c.UserId)) is null
            ? CommandResult.Fail(ErrorCode.NotFound, "User not found.") : null;
    }

    private static CommandResult? ValidateRegisterDataServer(RegisterDataServer c)
    {
        if (string.IsNullOrWhiteSpace(c.NodeId))
            return CommandResult.Fail(ErrorCode.BadRequest, "NodeId must not be empty.");
        if (string.IsNullOrWhiteSpace(c.Address))
            return CommandResult.Fail(ErrorCode.BadRequest, "Address must not be empty.");
        if (c.CapacityBytes < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "CapacityBytes cannot be negative.");
        if (c.FreeBytes < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "FreeBytes cannot be negative.");
        return null;
    }

    private CommandResult? ValidateUpdateHeartbeat(UpdateHeartbeat c)
    {
        if (string.IsNullOrWhiteSpace(c.NodeId))
            return CommandResult.Fail(ErrorCode.BadRequest, "NodeId must not be empty.");
        if (c.FreeBytes < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "FreeBytes cannot be negative.");
        if (c.ChunkCount < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "ChunkCount cannot be negative.");
        if (Scalar("SELECT 1 FROM data_servers WHERE id = $id", ("$id", c.NodeId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, $"Data server '{c.NodeId}' not registered.");
        return null;
    }

    private CommandResult? ValidateRemoveExcessReplica(RemoveExcessReplica c)
    {
        if (string.IsNullOrWhiteSpace(c.NodeId) || string.IsNullOrWhiteSpace(c.ChunkId) || c.ReplicationFactor < 1)
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid excess replica removal.");
        if (Scalar("SELECT 1 FROM data_servers WHERE id = $server", ("$server", c.NodeId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Data server not registered.");
        if (GetInFlightUploadChunkIds().Contains(c.ChunkId))
            return CommandResult.Fail(ErrorCode.Conflict, "Chunk belongs to an in-flight upload.");
        if (!CanRemoveReplica(c.NodeId, c.ChunkId, c.ReplicationFactor))
            return CommandResult.Fail(ErrorCode.Conflict, "Insufficient healthy replicas remain.");
        return null;
    }

    private CommandResult? ValidateRemoveChunkLocation(RemoveChunkLocation c)
    {
        if (string.IsNullOrWhiteSpace(c.NodeId) || string.IsNullOrWhiteSpace(c.ChunkId))
            return CommandResult.Fail(ErrorCode.BadRequest, "NodeId and ChunkId are required.");
        return null;
    }

    private CommandResult? ValidateAddChunkLocation(AddChunkLocation c)
    {
        if (string.IsNullOrWhiteSpace(c.NodeId) || string.IsNullOrWhiteSpace(c.ChunkId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid chunk location.");
        if (Scalar("SELECT 1 FROM chunks WHERE id = $chunk", ("$chunk", c.ChunkId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Chunk not found.");
        if (Scalar("SELECT 1 FROM data_servers WHERE id = $server", ("$server", c.NodeId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Data server not registered.");
        return null;
    }

    private CommandResult? ValidateRole(CreateRole c)
    {
        if (string.IsNullOrWhiteSpace(c.RoleId) || string.IsNullOrWhiteSpace(c.Name) || c.Permissions is null)
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid role.");
        if (Scalar("SELECT 1 FROM roles WHERE id = $id OR name = $name", ("$id", c.RoleId), ("$name", c.Name)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, "Role already exists.");
        return ValidatePermissions(c.Scope, c.Permissions);
    }

    private static CommandResult? ValidatePermissions(RoleScope scope, ValueList<string>? permissions)
    {
        if (permissions is null)
            return CommandResult.Fail(ErrorCode.BadRequest, "Role permissions are required.");
        string[] allowed = scope switch
        {
            RoleScope.System => [Permission.UserManage, Permission.GroupManage, Permission.RoleManage,
                Permission.ClusterView, Permission.ClusterManage, Permission.AuditView, Permission.OrgManage],
            RoleScope.Organization => [Permission.OrgMemberManage, Permission.OrgWorkspaceManage, Permission.OrgAuditView,
                Permission.ItemList, Permission.FileRead, Permission.FileWrite,
                Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete,
                Permission.ItemShare, Permission.VersionManage],
            RoleScope.Item => [Permission.ItemList, Permission.FileRead, Permission.FileWrite,
                Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete,
                Permission.ItemShare, Permission.VersionManage],
            _ => [],
        };
        if (allowed.Length == 0 || permissions.Distinct(StringComparer.Ordinal).Count() != permissions.Count ||
            permissions.Any(p => !allowed.Contains(p, StringComparer.Ordinal)))
            return CommandResult.Fail(ErrorCode.BadRequest, "Role has duplicate or invalid permissions.");
        return null;
    }

    private CommandResult? ValidateRoleUpdate(UpdateRole c)
    {
        if (string.IsNullOrWhiteSpace(c.RoleId))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid role id.");
        using var cmd = Command("SELECT scope FROM roles WHERE id = $id", ("$id", c.RoleId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return CommandResult.Fail(ErrorCode.NotFound, "Role not found.");
        if (c.RoleId is BuiltInRoles.AdminId or BuiltInRoles.AuditorId or BuiltInRoles.IamAdminId or BuiltInRoles.InfraAdminId or BuiltInRoles.OrgAdminId or BuiltInRoles.OrgMemberId or BuiltInRoles.OwnerId or BuiltInRoles.EditorId or BuiltInRoles.ViewerId)
            return CommandResult.Fail(ErrorCode.Forbidden, "Built-in roles cannot be changed.");
        return ValidatePermissions(Enum.Parse<RoleScope>(r.GetString(0)), c.Permissions);
    }

    private CommandResult? ValidateGrant(SetGrant c)
    {
        if (string.IsNullOrWhiteSpace(c.GrantId) || string.IsNullOrWhiteSpace(c.RoleId) ||
            string.IsNullOrWhiteSpace(c.SubjectId) || (c.ItemId is not null && string.IsNullOrWhiteSpace(c.ItemId)))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid grant id, role id, subject id, or item id.");
        if (Scalar("SELECT 1 FROM grants WHERE id = $id", ("$id", c.GrantId)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, "Grant already exists.");
        if (Scalar("SELECT 1 FROM roles WHERE id = $id", ("$id", c.RoleId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Role not found.");
        var subjectTable = c.SubjectType switch { SubjectType.User => "users", SubjectType.Group => "groups", _ => null };
        if (subjectTable is null)
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid grant subject type.");
        if (Scalar($"SELECT 1 FROM {subjectTable} WHERE id = $id", ("$id", c.SubjectId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Grant subject not found.");
        var roleScope = Scalar("SELECT scope FROM roles WHERE id = $id", ("$id", c.RoleId)) as string;
        if ((c.ItemId is null && roleScope != nameof(RoleScope.System)) ||
            (c.ItemId is not null && roleScope is not (nameof(RoleScope.Item) or nameof(RoleScope.Organization))))
            return CommandResult.Fail(ErrorCode.BadRequest, "Grant scope does not match role scope.");
        if (roleScope == nameof(RoleScope.Organization) && Scalar("SELECT 1 FROM organizations WHERE root_item_id = $id", ("$id", c.ItemId!)) is null)
            return CommandResult.Fail(ErrorCode.BadRequest, "Organization roles can only be granted on an organization root path (/orgs/<slug>).");
        if (c.ItemId is not null && Scalar("SELECT 1 FROM items WHERE id = $id", ("$id", c.ItemId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, "Grant item not found.");
        return null;
    }

    private CommandResult? ValidateBeginUpload(CommandBeginUpload c)
    {
        if (string.IsNullOrWhiteSpace(c.UploadId))
            return CommandResult.Fail(ErrorCode.BadRequest, "UploadId must not be empty.");
        if (string.IsNullOrWhiteSpace(c.ItemId) || c.ItemId == RootId)
            return CommandResult.Fail(ErrorCode.BadRequest, "ItemId is invalid.");
        if (string.IsNullOrWhiteSpace(c.ParentId))
            return CommandResult.Fail(ErrorCode.BadRequest, "ParentId is invalid.");
        if (string.IsNullOrWhiteSpace(c.Name) || !NamespacePath.IsValidSegment(c.Name))
            return CommandResult.Fail(ErrorCode.BadRequest, "Invalid file name.");
        if (string.IsNullOrWhiteSpace(c.CreatedBy))
            return CommandResult.Fail(ErrorCode.BadRequest, "CreatedBy must not be empty.");
        if (c.Size < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "Size cannot be negative.");
        if (c.BaseVersion < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "BaseVersion cannot be negative.");
        if (c.ChunkSize <= 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "ChunkSize must be positive.");

        if (Scalar("SELECT 1 FROM uploads WHERE id = $id", ("$id", c.UploadId)) is not null)
            return CommandResult.Fail(ErrorCode.AlreadyExists, $"Upload '{c.UploadId}' already exists.");

        if (c.ParentId != RootId)
        {
            var parentKind = Scalar("SELECT kind FROM items WHERE id = $v", ("$v", c.ParentId)) as string;
            if (parentKind is null)
                return CommandResult.Fail(ErrorCode.NotFound, "Parent folder does not exist.");
            if (parentKind != nameof(ItemKind.Folder))
                return CommandResult.Fail(ErrorCode.BadRequest, "Parent is not a folder.");
        }

        var existingItem = ReadItems($"SELECT {ItemColumns} FROM items WHERE id = $id", ("$id", c.ItemId)).FirstOrDefault();
        if (existingItem is not null)
        {
            if (existingItem.Kind != ItemKind.File)
                return CommandResult.Fail(ErrorCode.BadRequest, "Item is not a file.");
            if (existingItem.CurrentVersion != c.BaseVersion)
                return CommandResult.Fail(ErrorCode.Conflict, $"BaseVersion {c.BaseVersion} does not match current version {existingItem.CurrentVersion}.", VersionDetails(existingItem.CurrentVersion));
        }
        else
        {
            if (c.BaseVersion != 0)
                return CommandResult.Fail(ErrorCode.Conflict, "BaseVersion must be 0 for a new file.", VersionDetails(0));

            var sibling = Scalar("SELECT 1 FROM items WHERE parent_id = $p AND name = $n", ("$p", c.ParentId), ("$n", c.Name));
            if (sibling is not null)
                return CommandResult.Fail(ErrorCode.AlreadyExists, $"Item '{c.Name}' already exists in parent.");
        }

        var wsUserId = FindWorkspaceOwnerUserIdForItemOrParent(c.ParentId);
        if (!string.IsNullOrEmpty(wsUserId))
        {
            var ws = FindWorkspaceByUserId(wsUserId);
            if (ws is not null)
            {
                var pending = GetWorkspacePendingBytes(wsUserId);
                if (ws.QuotaLimitBytes - ws.UsedBytes - pending < c.Size)
                {
                    return CommandResult.Fail(
                        ErrorCode.QuotaExceeded,
                        $"Workspace storage quota exceeded ({ws.UsedBytes + pending + c.Size} > {ws.QuotaLimitBytes} bytes).");
                }
            }
        }

        return null;
    }

    private CommandResult? ValidateCommitUpload(CommandCommitUpload c)
    {
        if (string.IsNullOrWhiteSpace(c.UploadId))
            return CommandResult.Fail(ErrorCode.BadRequest, "UploadId must not be empty.");
        if (c.Checksums is null)
            return CommandResult.Fail(ErrorCode.BadRequest, "Checksums must not be null.");
        if (c.KeepVersions < 0)
            return CommandResult.Fail(ErrorCode.BadRequest, "KeepVersions cannot be negative.");

        var upload = FindUpload(c.UploadId);
        if (upload is null)
            return CommandResult.Fail(ErrorCode.NotFound, $"Upload '{c.UploadId}' not found.");

        if (c.Checksums.Count != upload.Chunks.Count)
            return CommandResult.Fail(ErrorCode.BadRequest, $"Expected {upload.Chunks.Count} checksums, got {c.Checksums.Count}.");

        var expectedByChunkId = upload.Chunks.ToDictionary(ch => ch.ChunkId);
        var seenChunkIds = new HashSet<string>(StringComparer.Ordinal);
        long totalSize = 0;

        for (var i = 0; i < c.Checksums.Count; i++)
        {
            var actual = c.Checksums[i];
            if (actual is null)
                return CommandResult.Fail(ErrorCode.BadRequest, $"Checksum at index {i} cannot be null.");
            if (string.IsNullOrWhiteSpace(actual.ChunkId))
                return CommandResult.Fail(ErrorCode.BadRequest, $"ChunkId at index {i} must not be empty.");
            if (!seenChunkIds.Add(actual.ChunkId))
                return CommandResult.Fail(ErrorCode.BadRequest, $"Duplicate checksum for chunk '{actual.ChunkId}'.");
            if (!expectedByChunkId.TryGetValue(actual.ChunkId, out var planned))
                return CommandResult.Fail(ErrorCode.BadRequest, $"Unexpected chunk '{actual.ChunkId}' for upload.");

            var expectedSize = Math.Min((long)upload.ChunkSize, upload.Size - (long)planned.Index * upload.ChunkSize);
            if (actual.Size != expectedSize)
                return CommandResult.Fail(ErrorCode.BadRequest, $"Chunk '{actual.ChunkId}' size mismatch: expected {expectedSize}, got {actual.Size}.");

            if (!IsLowerHex64(actual.Sha256))
                return CommandResult.Fail(ErrorCode.BadRequest, $"Chunk '{actual.ChunkId}' SHA-256 is not a valid 64-character lowercase hex string.");

            totalSize += actual.Size;
        }

        if (totalSize != upload.Size)
            return CommandResult.Fail(ErrorCode.BadRequest, $"Total chunk size ({totalSize}) does not match upload size ({upload.Size}).");

        var existingItem = ReadItems($"SELECT {ItemColumns} FROM items WHERE id = $id", ("$id", upload.ItemId)).FirstOrDefault();
        if (existingItem is not null)
        {
            if (existingItem.CurrentVersion != upload.BaseVersion)
                return CommandResult.Fail(ErrorCode.Conflict, $"File version has changed to {existingItem.CurrentVersion}.", VersionDetails(existingItem.CurrentVersion));
        }
        else
        {
            if (upload.BaseVersion != 0)
                return CommandResult.Fail(ErrorCode.Conflict, "File does not exist.", VersionDetails(0));

            if (upload.ParentId != RootId && Scalar("SELECT 1 FROM items WHERE id = $p", ("$p", upload.ParentId)) is null)
                return CommandResult.Fail(ErrorCode.NotFound, "Parent folder no longer exists.");

            using var siblingCmd = Command(
                "SELECT kind, current_version FROM items WHERE parent_id = $p AND name = $n",
                ("$p", upload.ParentId), ("$n", upload.Name));
            using var siblingReader = siblingCmd.ExecuteReader();
            if (siblingReader.Read())
            {
                var siblingKind = siblingReader.GetString(0);
                var siblingVersion = siblingReader.GetInt32(1);
                if (string.Equals(siblingKind, "File", StringComparison.Ordinal))
                {
                    return CommandResult.Fail(
                        ErrorCode.Conflict,
                        $"File '{upload.Name}' already exists at version {siblingVersion}.",
                        VersionDetails(siblingVersion));
                }

                return CommandResult.Fail(ErrorCode.AlreadyExists, $"Item '{upload.Name}' already exists.");
            }

            if (Scalar("SELECT 1 FROM roles WHERE id = $id", ("$id", BuiltInRoles.OwnerId)) is not null &&
                Scalar("SELECT 1 FROM users WHERE id = $id", ("$id", upload.CreatedBy)) is not null &&
                Scalar("SELECT 1 FROM grants WHERE id = $id", ("$id", "g-owner-" + upload.ItemId)) is not null)
                return CommandResult.Fail(ErrorCode.AlreadyExists, "Owner grant id already exists.");
        }

        return null;
    }

    private static bool IsLowerHex64(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
        foreach (var ch in s)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                return false;
        }
        return true;
    }

    private CommandResult? ValidateAbortUpload(CommandAbortUpload c)
    {
        if (string.IsNullOrWhiteSpace(c.UploadId))
            return CommandResult.Fail(ErrorCode.BadRequest, "UploadId must not be empty.");
        if (Scalar("SELECT 1 FROM uploads WHERE id = $id", ("$id", c.UploadId)) is null)
            return CommandResult.Fail(ErrorCode.NotFound, $"Upload '{c.UploadId}' not found.");
        return null;
    }

    private static Dictionary<string, JsonElement> VersionDetails(int currentVersion)
    {
        using var doc = JsonDocument.Parse($"{{\"currentVersion\":{currentVersion}}}");
        return new Dictionary<string, JsonElement>
        {
            ["currentVersion"] = doc.RootElement.GetProperty("currentVersion").Clone()
        };
    }

    private List<ItemInfo> ReadItems(string sql, params (string, object)[] args)
    {
        var rows = new List<(string Id, string Parent, string Name, string Kind, string Owner, int Ver, long Size, string At)>();
        using (var cmd = Command(sql, args))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetInt64(6), r.GetString(7)));
        }
        return rows.Select(x => ToItem(x.Id, x.Parent, x.Name, x.Kind, x.Owner, x.Ver, x.Size, x.At)).ToList();
    }

    private ItemInfo ToItem(string id, string parentId, string name, string kind, string owner, int version, long size, string modifiedAt)
    {
        var parts = new Stack<string>();
        parts.Push(name);
        var p = parentId;
        while (p != RootId)
        {
            using var cmd = Command("SELECT parent_id, name FROM items WHERE id = $v", ("$v", p));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) break;
            p = r.GetString(0);
            parts.Push(r.GetString(1));
        }
        var ownerUsername = Scalar("SELECT username FROM users WHERE id = $v", ("$v", owner)) as string;
        return new ItemInfo(id, "/" + string.Join('/', parts), name, Enum.Parse<ItemKind>(kind), size, owner, version, Parse(modifiedAt), ownerUsername);
    }

    private UserCredentials? ReadUser(string column, string value)
    {
        using var cmd = Command($"SELECT id, username, password_hash, salt, disabled FROM users WHERE {column} = $v", ("$v", value));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new UserCredentials(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4) != 0) : null;
    }

    private static string Format(DateTime t) => t.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static DateTime Parse(string s) =>
        DateTime.ParseExact(s, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private SqliteCommand Command(string sql, params (string Name, object Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd;
    }

    private object? Scalar(string sql, params (string, object)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteScalar();
    }

    private void Exec(string sql, params (string, object)[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }
}

public sealed record RepairCandidateChunk(
    string ChunkId,
    long Size,
    string Sha256,
    IReadOnlyList<string> AliveServerIds,
    IReadOnlyList<string> AllServerIds);
