using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;
using Dfs.MetadataServer.Store;

namespace Dfs.MetadataServer.Security;

/// <summary>Evaluates system and inherited item grants without writing to the store.</summary>
public sealed class RbacAuthorizer(IMetadataStore store) : IAuthorizer
{
    private static readonly HashSet<string> SystemPermissions =
    [
        Permission.UserManage, Permission.GroupManage, Permission.RoleManage,
        Permission.ClusterView, Permission.ClusterManage, Permission.AuditView, Permission.OrgManage,
    ];

    private static readonly HashSet<string> OrgPermissions =
    [
        Permission.OrgMemberManage, Permission.OrgWorkspaceManage, Permission.OrgAuditView,
    ];

    private static readonly HashSet<string> ItemPermissions =
    [
        Permission.ItemList, Permission.FileRead, Permission.FileWrite,
        Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete,
        Permission.ItemShare, Permission.VersionManage,
    ];

    /// <inheritdoc />
    public async Task<AuthorizationResult> AuthorizeAsync(string userId, string permission, string? itemId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(permission))
            return AuthorizationResult.Deny("Missing user or permission.");
        var isSystem = SystemPermissions.Contains(permission);
        var isOrg = OrgPermissions.Contains(permission);
        if ((!isSystem && !isOrg && !ItemPermissions.Contains(permission)) || (isSystem && itemId is not null) || (isOrg && itemId is null))
            return AuthorizationResult.Deny("Permission scope is invalid.");

        var user = await store.FindUserByIdAsync(userId, cancellationToken);
        if (user is null || user.Disabled)
            return AuthorizationResult.Deny("User does not exist or is disabled.");

        var isRoot = !isSystem && (itemId is null || itemId == SqliteMetadataState.RootId);
        ItemInfo? item = null;
        if (!isSystem && !isRoot)
        {
            item = await store.FindItemByIdAsync(itemId!, cancellationToken);
            if (item is null) return AuthorizationResult.Deny("Item does not exist.");
        }

        var groupIds = (await store.ListGroupsAsync(cancellationToken))
            .Where(group => group.MemberIds.Contains(userId))
            .Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        var roles = (await store.ListRolesAsync(cancellationToken)).ToDictionary(role => role.Id, StringComparer.Ordinal);
        var grants = await store.ListGrantsAsync(null, null, false, cancellationToken);

        bool BelongsToUser(GrantInfo grant) => grant.SubjectType switch
        {
            SubjectType.User => grant.SubjectId == userId,
            SubjectType.Group => groupIds.Contains(grant.SubjectId),
            _ => false,
        };

        // Tenant isolation: System Admin manages high-level platform entities (/, /home, /orgs) only
        // and does NOT receive automatic wildcard permissions inside private organizations (/orgs/<slug>)
        // or private user workspaces (/home/<user>). Inside them, System Admin is evaluated strictly by explicit grants.
        var isTenantIsolated = item is not null &&
            (item.Path.StartsWith("/orgs/", StringComparison.Ordinal) ||
             item.Path.StartsWith("/home/", StringComparison.Ordinal));

        foreach (var grant in grants.Where(g => g.ItemId is null && BelongsToUser(g)))
        {
            if (grant.RoleId == BuiltInRoles.AdminId && roles.ContainsKey(BuiltInRoles.AdminId) && !isTenantIsolated)
                return AuthorizationResult.Allow("Admin system grant.");
            if (isSystem && roles.TryGetValue(grant.RoleId, out var role) &&
                role.Scope == RoleScope.System && role.Permissions.Contains(permission))
                return AuthorizationResult.Allow($"System grant for role {role.Name}.");
        }

        if (isSystem) return AuthorizationResult.Deny("No matching system grant.");
        if (isRoot) return AuthorizationResult.Deny("Only an Admin may access the root.");

        if (item!.Id == SqliteMetadataState.OrgsRootId || string.Equals(item.Path, "/orgs", StringComparison.Ordinal))
            return AuthorizationResult.Deny("Only an Admin may access /orgs.");
        if (item!.Id == SqliteMetadataState.HomeRootId || string.Equals(item.Path, "/home", StringComparison.Ordinal))
            return AuthorizationResult.Deny("Only an Admin may access /home.");

        var orderedAncestorIds = new List<string>();
        var currentPath = item.Path;
        while (true)
        {
            var ancestor = await store.FindItemByPathAsync(currentPath, cancellationToken);
            if (ancestor is null) break;
            orderedAncestorIds.Add(ancestor.Id);
            var separator = currentPath.LastIndexOf('/');
            if (separator <= 0) break;
            currentPath = currentPath[..separator];
        }

        // Nearest-Ancestor Lookup: walk from the target item up to its ancestors and stop at
        // the closest level that has at least one matching user or group item grant.
        foreach (var ancestorId in orderedAncestorIds)
        {
            var matchingGrants = grants
                .Where(g => g.ItemId == ancestorId && BelongsToUser(g))
                .ToList();
            if (matchingGrants.Count == 0) continue;

            foreach (var grant in matchingGrants)
            {
                if (roles.TryGetValue(grant.RoleId, out var role) &&
                    (role.Scope == RoleScope.Item || role.Scope == RoleScope.Organization) && role.Permissions.Contains(permission))
                    return AuthorizationResult.Allow($"Inherited item grant for role {role.Name}.");
            }

            return AuthorizationResult.Deny("Nearest item grant does not include the required permission.");
        }

        return AuthorizationResult.Deny("No matching item grant.");
    }
}
