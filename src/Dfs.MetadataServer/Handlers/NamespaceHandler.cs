using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;
using CommandCreateFolder = Dfs.Shared.Commands.CreateFolder;
using CommandDeleteItem = Dfs.Shared.Commands.DeleteItem;
using CreateFolderRequest = Dfs.Shared.Messages.CreateFolder;
using DeleteItemRequest = Dfs.Shared.Messages.DeleteItem;

namespace Dfs.MetadataServer.Handlers;

/// <summary>Handles namespace protocol requests against <see cref="IMetadataStore"/>.</summary>
public sealed class NamespaceHandler
{
    private const string DefaultUserId = "system";

    private static readonly ItemInfo RootItem = new(
        SqliteMetadataState.RootId,
        "/",
        "/",
        ItemKind.Folder,
        0,
        DefaultUserId,
        0,
        DateTime.UnixEpoch);

    private readonly IMetadataStore _store;
    private readonly IAuthorizer _authorizer;
    private readonly ChunkGarbageCollector? _garbageCollector;

    /// <summary>Initializes a new instance of <see cref="NamespaceHandler"/>.</summary>
    /// <param name="store">The metadata store backing all queries and deterministic commands.</param>
    /// <param name="authorizer">Authorizer required for every namespace operation.</param>
    /// <param name="garbageCollector">Optional garbage collector for deleted chunk reclamation.</param>
    public NamespaceHandler(IMetadataStore store, IAuthorizer authorizer, ChunkGarbageCollector? garbageCollector = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _authorizer = authorizer ?? throw new ArgumentNullException(nameof(authorizer));
        _garbageCollector = garbageCollector;
    }

    /// <summary>Returns true when <paramref name="type"/> is a supported namespace message type.</summary>
    public static bool CanHandle(MessageType type) => type is
        MessageType.ListDir or
        MessageType.Stat or
        MessageType.ListVersions or
        MessageType.CreateFolder or
        MessageType.Rename or
        MessageType.Move or
        MessageType.DeleteItem;

    /// <summary>Dispatches a raw namespace request frame and returns the encoded response frame.</summary>
    public async Task<RawFrame> HandleAsync(RawFrame frame, CancellationToken cancellationToken = default)
    {
        switch (frame.Type)
        {
            case MessageType.ListDir:
            {
                var req = FrameSerialization.DeserializeJson<ListDir>(frame.Payload);
                var res = await ListDirAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.ListDirResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.Stat:
            {
                var req = FrameSerialization.DeserializeJson<Stat>(frame.Payload);
                var res = await StatAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.StatResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.ListVersions:
            {
                var req = FrameSerialization.DeserializeJson<ListVersions>(frame.Payload);
                var res = await ListVersionsAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.ListVersionsResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.CreateFolder:
            {
                var req = FrameSerialization.DeserializeJson<CreateFolderRequest>(frame.Payload);
                var res = await CreateFolderAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.CreateFolderResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.Rename:
            {
                var req = FrameSerialization.DeserializeJson<Rename>(frame.Payload);
                var res = await RenameAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.RenameResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.Move:
            {
                var req = FrameSerialization.DeserializeJson<Move>(frame.Payload);
                var res = await MoveAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.MoveResponse, FrameSerialization.SerializeJson(res));
            }
            case MessageType.DeleteItem:
            {
                var req = FrameSerialization.DeserializeJson<DeleteItemRequest>(frame.Payload);
                var res = await DeleteItemAsync(req, cancellationToken).ConfigureAwait(false);
                return new RawFrame(MessageType.DeleteItemResponse, FrameSerialization.SerializeJson(res));
            }
            default:
                throw new DfsException(ErrorCode.BadRequest, $"Unsupported namespace message type {frame.Type}.");
        }
    }

    /// <summary>Lists direct children of a folder path.</summary>
    public async Task<ListDirResponse> ListDirAsync(ListDir request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TryParseAbsolute(request.Path, out var segments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid path '{request.Path}'.");
        }

        string folderId;
        var navigationPaths = new HashSet<string>(StringComparer.Ordinal);
        if (segments.Length == 0)
        {
            await AuthorizeAsync(userId, Permission.ItemList, SqliteMetadataState.RootId, cancellationToken).ConfigureAwait(false);
            folderId = SqliteMetadataState.RootId;
        }
        else
        {
            var path = "/" + string.Join('/', segments);
            var candidate = await _store.FindItemByPathAsync(path, cancellationToken).ConfigureAwait(false);
            ItemInfo item;
            if (candidate is not null && !(await _authorizer.AuthorizeAsync(userId, Permission.ItemList, candidate.Id, cancellationToken).ConfigureAwait(false)).Allowed)
            {
                navigationPaths = await GetOrganizationNavigationPathsAsync(userId, path, cancellationToken).ConfigureAwait(false);
                if (navigationPaths.Count == 0)
                    throw new DfsException(ErrorCode.Forbidden, "Access denied.");
                item = candidate;
            }
            else
            {
                item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
                    _store, _authorizer, userId, segments, Permission.ItemList, Permission.ItemList, cancellationToken).ConfigureAwait(false);
            }
            if (item.Kind != ItemKind.Folder)
            {
                throw new DfsException(ErrorCode.BadRequest, $"Path '{request.Path}' is not a folder.");
            }
            folderId = item.Id;
        }

        var children = await _store.ListChildrenAsync(folderId, cancellationToken).ConfigureAwait(false);
        var visible = new List<ItemInfo>();
        var isAdminContainerListing = folderId == SqliteMetadataState.HomeRootId || folderId == SqliteMetadataState.OrgsRootId;
        foreach (var child in children)
        {
            if (isAdminContainerListing)
            {
                visible.Add(child);
                continue;
            }
            if (navigationPaths.Count > 0)
            {
                if (navigationPaths.Contains(child.Path)) visible.Add(child);
                continue;
            }
            var decision = await _authorizer.AuthorizeAsync(userId, Permission.ItemList, child.Id, cancellationToken)
                .ConfigureAwait(false);
            if (decision.Allowed) visible.Add(child);
            else
            {
                var audit = await _store.SubmitAsync(new RecordAudit(userId, nameof(MessageType.ListDir), child.Path,
                    false, DateTime.UtcNow), cancellationToken).ConfigureAwait(false);
                if (!audit.Success)
                    throw new DfsException(audit.Error ?? ErrorCode.Internal, audit.Message ?? "Failed to record audit.", audit.Details);
            }
        }
        return new ListDirResponse(request.RequestId, new ValueList<ItemInfo>(visible));
    }

    // Expose only the path leading to an explicitly accessible item inside the user's organization.
    private async Task<HashSet<string>> GetOrganizationNavigationPathsAsync(string userId, string path, CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var org = (await _store.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(o => o.MemberIds.Contains(userId) &&
                (path == o.RootPath || path.StartsWith(o.RootPath + "/", StringComparison.Ordinal)));
        if (org is null) return paths;
        var groups = (await _store.ListGroupsAsync(cancellationToken).ConfigureAwait(false))
            .Where(g => g.MemberIds.Contains(userId)).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var grants = await _store.ListGrantsAsync(null, null, false, cancellationToken).ConfigureAwait(false);
        foreach (var grant in grants)
        {
            if (grant.ItemId is null || grant.Path is null || !grant.Path.StartsWith(path + "/", StringComparison.Ordinal)) continue;
            if (!(grant.SubjectType == SubjectType.User && grant.SubjectId == userId) &&
                !(grant.SubjectType == SubjectType.Group && groups.Contains(grant.SubjectId))) continue;
            if (!(await _authorizer.AuthorizeAsync(userId, Permission.ItemList, grant.ItemId, cancellationToken).ConfigureAwait(false)).Allowed) continue;
            var nextSlash = grant.Path.IndexOf('/', path.Length + 1);
            paths.Add(nextSlash < 0 ? grant.Path : grant.Path[..nextSlash]);
        }
        return paths;
    }

    /// <summary>Returns metadata for an item path (or the synthetic root item for <c>"/"</c>).</summary>
    public async Task<StatResponse> StatAsync(Stat request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TryParseAbsolute(request.Path, out var segments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid path '{request.Path}'.");
        }

        if (segments.Length == 0)
        {
            await AuthorizeAsync(userId, Permission.ItemList, SqliteMetadataState.RootId, cancellationToken).ConfigureAwait(false);
            return new StatResponse(request.RequestId, RootItem);
        }

        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            _store, _authorizer, userId, segments, Permission.ItemList, Permission.ItemList, cancellationToken).ConfigureAwait(false);
        return new StatResponse(request.RequestId, item);
    }

    /// <summary>Lists retained versions of a file ordered newest first.</summary>
    public async Task<ListVersionsResponse> ListVersionsAsync(ListVersions request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TryParseAbsolute(request.Path, out var segments) || segments.Length == 0)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid file path '{request.Path}'.");
        }

        var normalizedPath = "/" + string.Join('/', segments);
        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            _store, _authorizer, userId, segments, Permission.FileRead, Permission.ItemList, cancellationToken).ConfigureAwait(false);
        if (item.Kind != ItemKind.File)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Path '{normalizedPath}' is not a file.");
        }

        var versions = await _store.ListVersionsAsync(item.Id, cancellationToken).ConfigureAwait(false);
        return new ListVersionsResponse(request.RequestId, new ValueList<VersionInfo>(versions));
    }

    /// <summary>Creates a new folder via deterministic command submission to <see cref="IMetadataStore"/>.</summary>
    public async Task<CreateFolderResponse> CreateFolderAsync(CreateFolderRequest request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TrySplitParent(request.Path, out var parentPath, out var name))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid folder path '{request.Path}'.");
        }

        var parent = await AuthorizationPathResolver.ResolveParentForCreateAuthorizedAsync(
            _store, _authorizer, userId, parentPath, Permission.ItemCreate, cancellationToken).ConfigureAwait(false);
        var parentId = parent?.Id ?? SqliteMetadataState.RootId;

        var itemId = "i-" + Guid.NewGuid().ToString("N");
        var cmd = new CommandCreateFolder(itemId, parentId, name, userId, DateTime.UtcNow);
        await SubmitOrThrowAsync(cmd, "Failed to create folder.", cancellationToken).ConfigureAwait(false);

        var created = await GetItemByIdOrThrowAsync(itemId, cancellationToken).ConfigureAwait(false);
        return new CreateFolderResponse(request.RequestId, created);
    }

    /// <summary>Renames an existing file or folder via deterministic command submission to <see cref="IMetadataStore"/>.</summary>
    public async Task<RenameResponse> RenameAsync(Rename request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TrySplitParent(request.Path, out var parentPath, out _) ||
            !NamespacePath.TryParseAbsolute(request.Path, out var segments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid item path '{request.Path}'.");
        }

        if (request.NewName is null || !NamespacePath.IsValidSegment(request.NewName))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid new name '{request.NewName}'.");
        }

        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            _store, _authorizer, userId, segments, Permission.ItemRename, Permission.ItemRename, cancellationToken).ConfigureAwait(false);
        await AuthorizeParentMutationAsync(userId, parentPath, item, Permission.ItemRename, cancellationToken).ConfigureAwait(false);

        var cmd = new RenameItem(item.Id, request.NewName, DateTime.UtcNow);
        await SubmitOrThrowAsync(cmd, "Failed to rename item.", cancellationToken).ConfigureAwait(false);

        var updated = await GetItemByIdOrThrowAsync(item.Id, cancellationToken).ConfigureAwait(false);
        return new RenameResponse(request.RequestId, updated);
    }

    /// <summary>Moves an existing file or folder to another folder via deterministic command submission to <see cref="IMetadataStore"/>.</summary>
    public async Task<MoveResponse> MoveAsync(Move request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TrySplitParent(request.Path, out var parentPath, out _) ||
            !NamespacePath.TryParseAbsolute(request.Path, out var sourceSegments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid source path '{request.Path}'.");
        }

        if (!NamespacePath.TryParseAbsolute(request.NewParentPath, out var destSegments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid destination path '{request.NewParentPath}'.");
        }

        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            _store, _authorizer, userId, sourceSegments, Permission.ItemRename, Permission.ItemRename, cancellationToken).ConfigureAwait(false);
        await AuthorizeParentMutationAsync(userId, parentPath, item, Permission.ItemRename, cancellationToken).ConfigureAwait(false);

        var srcOrgSlug = ExtractOrgSlug(sourceSegments);
        var dstOrgSlug = ExtractOrgSlug(destSegments);
        if (!string.Equals(srcOrgSlug, dstOrgSlug, StringComparison.Ordinal))
        {
            var canCrossOrgMove = (await _authorizer.AuthorizeAsync(userId, Permission.OrgManage, null, cancellationToken).ConfigureAwait(false)).Allowed
                || (await _authorizer.AuthorizeAsync(userId, Permission.UserManage, null, cancellationToken).ConfigureAwait(false)).Allowed;
            if (!canCrossOrgMove)
            {
                throw new DfsException(ErrorCode.Forbidden, "Moving items across organization boundaries is not permitted.");
            }
        }

        ItemInfo? destination;
        if (destSegments.Length == 0)
        {
            await AuthorizeAsync(userId, Permission.ItemCreate, SqliteMetadataState.RootId, cancellationToken).ConfigureAwait(false);
            destination = null;
        }
        else
        {
            destination = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
                _store, _authorizer, userId, destSegments, Permission.ItemCreate, Permission.ItemCreate, cancellationToken).ConfigureAwait(false);
            EnsureFolder(destination, request.NewParentPath);
        }

        var isAdmin = await AuthorizationPathResolver.IsSystemAdminAsync(_store, userId, cancellationToken).ConfigureAwait(false);
        if (!isAdmin)
        {
            var srcWs = await _store.FindWorkspaceByItemIdAsync(item.Id, cancellationToken).ConfigureAwait(false);
            var dstWs = destination is null
                ? null
                : await _store.FindWorkspaceByItemIdAsync(destination.Id, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(srcWs?.UserId, dstWs?.UserId, StringComparison.Ordinal))
            {
                throw new DfsException(ErrorCode.Forbidden, "Cannot move items across workspaces.");
            }
        }

        var newParentId = destination?.Id ?? SqliteMetadataState.RootId;

        var cmd = new MoveItem(item.Id, newParentId, DateTime.UtcNow);
        await SubmitOrThrowAsync(cmd, "Failed to move item.", cancellationToken).ConfigureAwait(false);

        var updated = await GetItemByIdOrThrowAsync(item.Id, cancellationToken).ConfigureAwait(false);
        return new MoveResponse(request.RequestId, updated);
    }

    /// <summary>Deletes a file or folder subtree via deterministic command submission to <see cref="IMetadataStore"/>.</summary>
    public async Task<DeleteItemResponse> DeleteItemAsync(DeleteItemRequest request, CancellationToken cancellationToken = default)
    {
        var userId = await ResolveUserAsync(request.RequestId, request.Session, cancellationToken).ConfigureAwait(false);
        if (!NamespacePath.TrySplitParent(request.Path, out var parentPath, out _) ||
            !NamespacePath.TryParseAbsolute(request.Path, out var segments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid item path '{request.Path}'.");
        }

        var item = await AuthorizationPathResolver.ResolveExistingItemAuthorizedAsync(
            _store, _authorizer, userId, segments, Permission.ItemDelete, Permission.ItemDelete, cancellationToken).ConfigureAwait(false);
        await AuthorizeParentMutationAsync(userId, parentPath, item, Permission.ItemDelete, cancellationToken).ConfigureAwait(false);

        var chunksToCollect = _garbageCollector is not null
            ? await CollectSubtreeChunksAsync(item, cancellationToken).ConfigureAwait(false)
            : null;

        var cmd = new CommandDeleteItem(item.Id, DateTime.UtcNow);
        await SubmitOrThrowAsync(cmd, "Failed to delete item.", cancellationToken).ConfigureAwait(false);

        if (chunksToCollect is { Count: > 0 })
        {
            _garbageCollector!.EnqueueChunks(chunksToCollect);
        }

        return new DeleteItemResponse(request.RequestId);
    }

    private async Task<List<ChunkRecord>> CollectSubtreeChunksAsync(ItemInfo root, CancellationToken cancellationToken)
    {
        var collected = new List<ChunkRecord>();
        var stack = new Stack<ItemInfo>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.Kind == ItemKind.File)
            {
                var versions = await _store.ListVersionsAsync(current.Id, cancellationToken).ConfigureAwait(false);
                foreach (var version in versions)
                {
                    var chunks = await _store.GetVersionChunksAsync(current.Id, version.Version, cancellationToken).ConfigureAwait(false);
                    if (chunks.Count > 0)
                    {
                        collected.AddRange(chunks);
                    }
                }
            }
            else if (current.Kind == ItemKind.Folder)
            {
                var children = await _store.ListChildrenAsync(current.Id, cancellationToken).ConfigureAwait(false);
                foreach (var child in children)
                {
                    stack.Push(child);
                }
            }
        }

        return collected;
    }

    private static string? ExtractOrgSlug(IReadOnlyList<string> segments) =>
        segments.Count >= 2 && string.Equals(segments[0], "orgs", StringComparison.Ordinal)
            ? segments[1]
            : null;

    private async Task<string> ResolveUserAsync(string? requestId, string? session, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            throw new DfsException(ErrorCode.BadRequest, "RequestId is required.");
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new DfsException(ErrorCode.Unauthorized, "Session token is required.");
        }

        var record = await _store.FindSessionAsync(session, cancellationToken).ConfigureAwait(false);
        if (record is null || record.ExpiresAt <= DateTime.UtcNow)
        {
            throw new DfsException(ErrorCode.Unauthorized, "Invalid or expired session.");
        }

        var user = await _store.FindUserByIdAsync(record.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.Disabled)
        {
            throw new DfsException(ErrorCode.Unauthorized, "User does not exist or has been disabled.");
        }

        return record.UserId;
    }

    private async Task AuthorizeParentMutationAsync(
        string userId,
        string parentPath,
        ItemInfo item,
        string permission,
        CancellationToken cancellationToken)
    {
        if (item.Id == SqliteMetadataState.HomeRootId)
        {
            throw new DfsException(ErrorCode.Forbidden, "Cannot modify /home system folder.");
        }

        var ws = await _store.FindWorkspaceByItemIdAsync(item.Id, cancellationToken).ConfigureAwait(false);
        if (ws is not null && ws.RootItemId == item.Id)
        {
            throw new DfsException(ErrorCode.Forbidden, "Cannot delete, rename, or move a workspace root folder.");
        }

        var parentId = parentPath == "/"
            ? SqliteMetadataState.RootId
            : (await _store.FindItemByPathAsync(parentPath, cancellationToken).ConfigureAwait(false))?.Id
                ?? SqliteMetadataState.RootId;

        // Require mutation permission on the parent folder so shared-folder guests cannot
        // delete/rename/move the shared folder root itself, while still mutating items inside it.
        await AuthorizeAsync(userId, permission, parentId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ItemInfo> FindRequiredItemAsync(string path, CancellationToken cancellationToken) =>
        await _store.FindItemByPathAsync(path, cancellationToken).ConfigureAwait(false)
        ?? throw new DfsException(ErrorCode.NotFound, $"Path '{path}' not found.");

    private static void EnsureFolder(ItemInfo? folder, string path)
    {
        if (folder is not null && folder.Kind != ItemKind.Folder)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Path '{path}' is not a folder.");
        }
    }

    private async Task AuthorizeAsync(string userId, string permission, string? itemId, CancellationToken cancellationToken)
    {
        var result = await _authorizer.AuthorizeAsync(userId, permission, itemId, cancellationToken).ConfigureAwait(false);
        if (!result.Allowed)
        {
            throw new DfsException(ErrorCode.Forbidden, result.Reason);
        }
    }

    private async Task SubmitOrThrowAsync(IMetadataCommand command, string defaultMessage, CancellationToken cancellationToken)
    {
        var result = await _store.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new DfsException(result.Error ?? ErrorCode.BadRequest, result.Message ?? defaultMessage, result.Details);
        }
    }

    private async Task<ItemInfo> GetItemByIdOrThrowAsync(string itemId, CancellationToken cancellationToken) =>
        await _store.FindItemByIdAsync(itemId, cancellationToken).ConfigureAwait(false)
        ?? throw new DfsException(ErrorCode.Internal, $"Item '{itemId}' was not found after commit.");
}
