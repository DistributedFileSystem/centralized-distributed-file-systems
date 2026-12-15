using Dfs.MetadataServer.Store;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;

namespace Dfs.MetadataServer.Handlers;

/// <summary>
/// Resolves absolute paths against <see cref="IMetadataStore"/> while enforcing
/// anti-enumeration authorization checks before revealing <see cref="ErrorCode.NotFound"/>.
/// </summary>
internal static class AuthorizationPathResolver
{
    public static async Task<bool> IsSystemAdminAsync(IMetadataStore store, string userId, CancellationToken cancellationToken)
    {
        var systemGrants = await store.ListGrantsAsync(null, null, true, cancellationToken).ConfigureAwait(false);
        if (systemGrants.Any(g => g.RoleId == BuiltInRoles.AdminId && g.SubjectType == SubjectType.User && g.SubjectId == userId))
        {
            return true;
        }

        var groups = await store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
        var groupIds = groups.Where(g => g.MemberIds.Contains(userId)).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        return systemGrants.Any(g => g.RoleId == BuiltInRoles.AdminId && g.SubjectType == SubjectType.Group && groupIds.Contains(g.SubjectId));
    }

    /// <summary>
    /// Walks <paramref name="segments"/> from root to target.
    /// If the target exists, authorizes <paramref name="permission"/> on the target item before returning it.
    /// If any segment is missing, authorizes <paramref name="missingPrefixPermission"/> on the deepest existing ancestor
    /// before throwing <see cref="ErrorCode.NotFound"/> (returning <see cref="ErrorCode.Forbidden"/> when unauthorized).
    /// </summary>
    public static async Task<ItemInfo> ResolveExistingItemAuthorizedAsync(
        IMetadataStore store,
        IAuthorizer authorizer,
        string userId,
        string[] segments,
        string permission,
        string? missingPrefixPermission = null,
        CancellationToken cancellationToken = default)
    {
        if (segments.Length == 0)
        {
            throw new DfsException(ErrorCode.BadRequest, "Path must name an item.");
        }

        var effectiveMissingPermission = missingPrefixPermission ?? permission;
        var (target, lastExisting) = await WalkSegmentsAsync(store, segments, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            var anchorId = lastExisting?.Id ?? SqliteMetadataState.RootId;
            await EnsureAuthorizedAsync(authorizer, userId, effectiveMissingPermission, anchorId, cancellationToken).ConfigureAwait(false);

            var fullPath = "/" + string.Join('/', segments);
            throw new DfsException(ErrorCode.NotFound, $"Path '{fullPath}' not found.");
        }

        await EnsureAuthorizedAsync(authorizer, userId, permission, target.Id, cancellationToken).ConfigureAwait(false);
        return target;
    }

    /// <summary>
    /// Resolves the parent folder of a path being created and authorizes <paramref name="permissionOnParent"/>
    /// on the parent (or deepest existing ancestor if the parent does not exist) before revealing <see cref="ErrorCode.NotFound"/>.
    /// </summary>
    public static async Task<ItemInfo?> ResolveParentForCreateAuthorizedAsync(
        IMetadataStore store,
        IAuthorizer authorizer,
        string userId,
        string parentPath,
        string permissionOnParent,
        CancellationToken cancellationToken = default)
    {
        if (!NamespacePath.TryParseAbsolute(parentPath, out var parentSegments))
        {
            throw new DfsException(ErrorCode.BadRequest, $"Invalid parent path '{parentPath}'.");
        }

        if (parentSegments.Length == 0)
        {
            await EnsureAuthorizedAsync(authorizer, userId, permissionOnParent, SqliteMetadataState.RootId, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var (parent, lastExisting) = await WalkSegmentsAsync(store, parentSegments, cancellationToken).ConfigureAwait(false);
        if (parent is null)
        {
            var anchorId = lastExisting?.Id ?? SqliteMetadataState.RootId;
            await EnsureAuthorizedAsync(authorizer, userId, permissionOnParent, anchorId, cancellationToken).ConfigureAwait(false);
            throw new DfsException(ErrorCode.NotFound, $"Parent folder '{parentPath}' not found.");
        }

        await EnsureAuthorizedAsync(authorizer, userId, permissionOnParent, parent.Id, cancellationToken).ConfigureAwait(false);
        if (parent.Kind != ItemKind.Folder)
        {
            throw new DfsException(ErrorCode.BadRequest, $"Parent path '{parentPath}' is not a folder.");
        }

        return parent;
    }

    public static async Task EnsureAuthorizedAsync(
        IAuthorizer authorizer,
        string userId,
        string permission,
        string? itemId,
        CancellationToken cancellationToken = default)
    {
        var result = await authorizer.AuthorizeAsync(userId, permission, itemId, cancellationToken).ConfigureAwait(false);
        if (!result.Allowed)
        {
            throw new DfsException(ErrorCode.Forbidden, result.Reason);
        }
    }

    private static async Task<(ItemInfo? Target, ItemInfo? LastExisting)> WalkSegmentsAsync(
        IMetadataStore store,
        string[] segments,
        CancellationToken cancellationToken)
    {
        ItemInfo? lastExisting = null;
        var currentPath = string.Empty;

        for (var i = 0; i < segments.Length; i++)
        {
            currentPath += "/" + segments[i];
            var found = await store.FindItemByPathAsync(currentPath, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return (null, lastExisting);
            }

            lastExisting = found;
        }

        return (lastExisting, lastExisting);
    }
}
