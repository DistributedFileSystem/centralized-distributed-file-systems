using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;
using CreateFolderCommand = Dfs.Shared.Commands.CreateFolder;
using CreateGroupCommand = Dfs.Shared.Commands.CreateGroup;
using CreateRoleCommand = Dfs.Shared.Commands.CreateRole;
using CreateUserCommand = Dfs.Shared.Commands.CreateUser;
using RevokeGrantCommand = Dfs.Shared.Commands.RevokeGrant;
using SetGrantCommand = Dfs.Shared.Commands.SetGrant;
using SetGroupMemberCommand = Dfs.Shared.Commands.SetGroupMember;
using SetUserDisabledCommand = Dfs.Shared.Commands.SetUserDisabled;
using UpdateRoleCommand = Dfs.Shared.Commands.UpdateRole;

namespace Dfs.Tests.Security;

public sealed class RbacAuthorizerTests : IDisposable
{
    private static readonly DateTime At = new(2026, 11, 16, 10, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"dfs-rbac-{Guid.NewGuid():N}");

    private MetadataStore Open() => new(Path.Combine(_directory, "oplog.jsonl"), Path.Combine(_directory, "metadata.db"));

    [Fact]
    public async Task Only_admin_can_authorize_item_permissions_on_virtual_root()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        await AddUser(store, "alice");
        await AddUser(store, "bob");
        await AddUser(store, "carol");
        await Submit(store, new SetGrantCommand("admin-alice", BuiltInRoles.AdminId,
            SubjectType.User, "alice", null, At));
        await Submit(store, new CreateGroupCommand("admins", "Admins", At));
        await Submit(store, new SetGroupMemberCommand("admins", "bob", true, At));
        await Submit(store, new SetGrantCommand("admin-group", BuiltInRoles.AdminId,
            SubjectType.Group, "admins", null, At));

        var authorizer = new RbacAuthorizer(store);
        foreach (var rootId in new string?[] { null, "root" })
        {
            Assert.True((await authorizer.AuthorizeAsync("alice", Permission.ItemCreate, rootId)).Allowed);
            Assert.True((await authorizer.AuthorizeAsync("bob", Permission.ItemList, rootId)).Allowed);
            Assert.False((await authorizer.AuthorizeAsync("carol", Permission.ItemList, rootId)).Allowed);
        }
        var missing = await authorizer.AuthorizeAsync("alice", Permission.ItemList, "missing");
        Assert.False(missing.Allowed);
        Assert.Equal("Item does not exist.", missing.Reason);
    }

    [Fact]
    public async Task Invalid_rbac_ids_return_bad_request_without_entering_op_log()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        await AddUser(store, "alice");
        await Submit(store, new CreateGroupCommand("team", "Team", At));
        var logPath = Path.Combine(_directory, "oplog.jsonl");
        var linesBefore = File.ReadAllLines(logPath).Length;

        Dfs.Shared.Commands.IMetadataCommand[] invalid =
        [
            new CreateFolderCommand("folder", "root", "folder", null!, At),
            new CreateFolderCommand("folder", "root", "folder", " ", At),
            new SetGroupMemberCommand(null!, "alice", true, At),
            new SetGroupMemberCommand("team", "", true, At),
            new UpdateRoleCommand(null!, new ValueList<string>(), At),
            new UpdateRoleCommand(" ", new ValueList<string>(), At),
            new SetGrantCommand(null!, BuiltInRoles.AdminId, SubjectType.User, "alice", null, At),
            new SetGrantCommand("grant", "", SubjectType.User, "alice", null, At),
            new SetGrantCommand("grant", BuiltInRoles.AdminId, SubjectType.User, null!, null, At),
            new SetGrantCommand("grant", BuiltInRoles.ViewerId, SubjectType.User, "alice", " ", At),
            new RevokeGrantCommand(null!, At),
            new RevokeGrantCommand("", At),
        ];
        foreach (var command in invalid)
        {
            var result = await store.SubmitAsync(command);
            Assert.False(result.Success);
            Assert.Equal(ErrorCode.BadRequest, result.Error);
        }
        Assert.Equal(linesBefore, File.ReadAllLines(logPath).Length);
    }

    [Fact]
    public async Task Built_in_roles_are_seeded_once_with_fixed_permissions_and_cannot_be_updated()
    {
        using var store = Open();
        var seeder = new BuiltInRoleSeeder(store);
        await seeder.SeedAsync();
        var roles = await store.ListRolesAsync();

        Assert.Equal(9, roles.Count);
        Assert.All(roles, role => Assert.True(role.BuiltIn));
        Assert.Equal(new[] { Permission.AuditView, Permission.ClusterView },
            roles.Single(role => role.Id == BuiltInRoles.AuditorId).Permissions);
        Assert.Contains(Permission.VersionManage,
            roles.Single(role => role.Id == BuiltInRoles.OwnerId).Permissions);
        Assert.DoesNotContain(Permission.ItemShare,
            roles.Single(role => role.Id == BuiltInRoles.EditorId).Permissions);
        Assert.Equal(new[] { Permission.FileRead, Permission.ItemList },
            roles.Single(role => role.Id == BuiltInRoles.ViewerId).Permissions);

        var linesBefore = File.ReadAllLines(Path.Combine(_directory, "oplog.jsonl")).Length;
        await seeder.SeedAsync();
        Assert.Equal(linesBefore, File.ReadAllLines(Path.Combine(_directory, "oplog.jsonl")).Length);
        var update = await store.SubmitAsync(new UpdateRoleCommand(BuiltInRoles.ViewerId,
            new ValueList<string>([Permission.FileWrite]), At));
        Assert.False(update.Success);
        Assert.Equal(ErrorCode.Forbidden, update.Error);
    }

    [Fact]
    public async Task Owner_and_group_grants_inherit_to_descendants_but_not_to_ancestors()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        await AddUser(store, "alice");
        await AddUser(store, "bob");
        await AddUser(store, "carol");
        await Submit(store, new CreateFolderCommand("projects", "root", "projects", "alice", At));
        await Submit(store, new CreateFolderCommand("docs", "projects", "docs", "bob", At));
        await Submit(store, new CreateFolderCommand("leaf", "docs", "leaf", "bob", At));

        var ownerGrant = Assert.Single(await store.ListGrantsAsync("projects", "alice", false));
        Assert.Equal(BuiltInRoles.OwnerId, ownerGrant.RoleId);
        Assert.Equal("/projects", ownerGrant.Path);
        var authorizer = new RbacAuthorizer(store);
        Assert.True((await authorizer.AuthorizeAsync("alice", Permission.FileWrite, "leaf")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("carol", Permission.FileRead, "leaf")).Allowed);

        await Submit(store, new CreateGroupCommand("team", "Team", At));
        await Submit(store, new SetGroupMemberCommand("team", "carol", true, At));
        await Submit(store, new SetGrantCommand("viewer-team", BuiltInRoles.ViewerId,
            SubjectType.Group, "team", "projects", At));
        Assert.Contains("team", (await store.ListUsersAsync()).Single(u => u.Id == "carol").GroupIds);
        Assert.Contains("carol", (await store.ListGroupsAsync()).Single(g => g.Id == "team").MemberIds);
        Assert.True((await authorizer.AuthorizeAsync("carol", Permission.FileRead, "leaf")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("carol", Permission.FileWrite, "leaf")).Allowed);

        await Submit(store, new SetGrantCommand("editor-carol", BuiltInRoles.EditorId,
            SubjectType.User, "carol", "docs", At));
        Assert.True((await authorizer.AuthorizeAsync("carol", Permission.FileWrite, "leaf")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("carol", Permission.FileWrite, "projects")).Allowed);

        await Submit(store, new RevokeGrantCommand("editor-carol", At));
        await Submit(store, new SetGroupMemberCommand("team", "carol", false, At));
        Assert.False((await authorizer.AuthorizeAsync("carol", Permission.FileRead, "leaf")).Allowed);

        await Submit(store, new RevokeGrantCommand(ownerGrant.Id, At));
        Assert.False((await authorizer.AuthorizeAsync("alice", Permission.FileWrite, "leaf")).Allowed);
    }

    [Fact]
    public async Task Group_system_grant_is_included_in_login_permissions()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        Assert.True((await new UserCredentialService(store).CreateUserAsync("bob", "bob", "secret", At)).Success);
        await Submit(store, new CreateGroupCommand("auditors", "Auditors", At));
        await Submit(store, new SetGroupMemberCommand("auditors", "bob", true, At));
        await Submit(store, new SetGrantCommand("audit-team", BuiltInRoles.AuditorId,
            SubjectType.Group, "auditors", null, At));

        var response = await new SessionService(store).LoginAsync(new Login("login", "bob", "secret"));
        Assert.Contains(BuiltInRoles.Auditor, response.SystemRoles);
        Assert.Contains(Permission.AuditView, response.Permissions);
        Assert.DoesNotContain(Permission.UserManage, response.Permissions);
    }

    [Fact]
    public async Task System_grants_apply_to_user_or_group_and_disabled_users_are_denied()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        await AddUser(store, "alice");
        await AddUser(store, "bob");
        await Submit(store, new CreateFolderCommand("folder", "root", "folder", "alice", At));
        await Submit(store, new CreateGroupCommand("auditors", "Auditors", At));
        await Submit(store, new SetGroupMemberCommand("auditors", "bob", true, At));
        await Submit(store, new SetGrantCommand("audit-team", BuiltInRoles.AuditorId,
            SubjectType.Group, "auditors", null, At));
        var authorizer = new RbacAuthorizer(store);

        Assert.True((await authorizer.AuthorizeAsync("bob", Permission.ClusterView, null)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("bob", Permission.UserManage, null)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("bob", Permission.FileRead, "folder")).Allowed);

        await Submit(store, new SetGrantCommand("admin-bob", BuiltInRoles.AdminId,
            SubjectType.User, "bob", null, At));
        Assert.True((await authorizer.AuthorizeAsync("bob", Permission.UserManage, null)).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("bob", Permission.FileWrite, "folder")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("bob", Permission.FileRead, "missing")).Allowed);

        await Submit(store, new SetUserDisabledCommand("bob", true, At));
        Assert.False((await authorizer.AuthorizeAsync("bob", Permission.ClusterView, null)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("bob", Permission.FileWrite, "folder")).Allowed);
    }

    [Fact]
    public async Task Custom_role_updates_and_group_grants_survive_store_restart()
    {
        using (var store = Open())
        {
            await new BuiltInRoleSeeder(store).SeedAsync();
            await AddUser(store, "alice");
            await AddUser(store, "bob");
            await Submit(store, new CreateFolderCommand("folder", "root", "folder", "alice", At));
            await Submit(store, new CreateGroupCommand("team", "Team", At));
            await Submit(store, new SetGroupMemberCommand("team", "bob", true, At));
            await Submit(store, new CreateRoleCommand("custom", "Reader", RoleScope.Item,
                new ValueList<string>([Permission.ItemList]), At));
            await Submit(store, new SetGrantCommand("custom-grant", "custom", SubjectType.Group,
                "team", "folder", At));
            Assert.False((await new RbacAuthorizer(store).AuthorizeAsync("bob", Permission.FileRead, "folder")).Allowed);
            await Submit(store, new UpdateRoleCommand("custom", new ValueList<string>([Permission.FileRead]), At));
        }

        File.Delete(Path.Combine(_directory, "metadata.db"));
        using var reopened = Open();
        Assert.Equal(new[] { "team" }, (await reopened.ListUsersAsync()).Single(u => u.Id == "bob").GroupIds);
        Assert.True((await new RbacAuthorizer(reopened).AuthorizeAsync("bob", Permission.FileRead, "folder")).Allowed);
        Assert.False((await new RbacAuthorizer(reopened).AuthorizeAsync("bob", Permission.ItemList, "folder")).Allowed);
        Assert.Equal(9, (await reopened.ListRolesAsync()).Count(role => role.BuiltIn));
    }

    private static async Task AddUser(MetadataStore store, string name) =>
        await Submit(store, new CreateUserCommand(name, name, "hash", "salt", At));

    private static async Task Submit(MetadataStore store, Dfs.Shared.Commands.IMetadataCommand command) =>
        Assert.True((await store.SubmitAsync(command)).Success);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Organization_scope_grants_apply_to_org_root_and_descendants_with_isolation()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        var authorizer = new RbacAuthorizer(store);
        var now = DateTime.UtcNow;

        await store.SubmitAsync(new Dfs.Shared.Commands.CreateUser("u-org-admin", "orgadmin", "h", "s", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.CreateUser("u-org-member", "orgmember", "h", "s", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.CreateUser("u-outsider", "outsider", "h", "s", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.CreateGroup("g-eng", "eng-team", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetGroupMember("g-eng", "u-org-member", true, now));

        await store.SubmitAsync(new Dfs.Shared.Commands.CreateOrganization("org-acme", "Acme Corp", "acme", "org-root-acme", "u-org-admin", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetOrganizationMember("org-acme", "u-org-member", true, now));

        await store.SubmitAsync(new Dfs.Shared.Commands.SetGrant("gr-1", BuiltInRoles.OrgAdminId, SubjectType.User, "u-org-admin", "org-root-acme", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetGrant("gr-2", BuiltInRoles.OrgMemberId, SubjectType.Group, "g-eng", "org-root-acme", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.CreateFolder("fld-proj", "org-root-acme", "projects", "u-org-admin", now));

        Assert.True((await authorizer.AuthorizeAsync("u-org-admin", Permission.OrgMemberManage, "org-root-acme")).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("u-org-admin", Permission.ItemCreate, "fld-proj")).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("u-org-admin", Permission.FileWrite, "fld-proj")).Allowed);

        Assert.True((await authorizer.AuthorizeAsync("u-org-member", Permission.ItemList, "fld-proj")).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("u-org-member", Permission.FileRead, "fld-proj")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("u-org-member", Permission.ItemCreate, "fld-proj")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("u-org-member", Permission.OrgMemberManage, "org-root-acme")).Allowed);

        Assert.False((await authorizer.AuthorizeAsync("u-outsider", Permission.ItemList, "org-root-acme")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("u-outsider", Permission.FileRead, "fld-proj")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("u-org-member", Permission.ItemList, "orgs-root")).Allowed);

        var orgs = await store.ListOrganizationsAsync();
        Assert.Single(orgs);
        Assert.Equal("/orgs/acme", orgs[0].RootPath);
        Assert.Contains("u-org-member", orgs[0].MemberIds);
    }

    [Fact]
    public async Task System_admin_does_not_get_wildcard_permissions_inside_private_organization()
    {
        using var store = Open();
        await new BuiltInRoleSeeder(store).SeedAsync();
        var authorizer = new RbacAuthorizer(store);
        var now = DateTime.UtcNow;

        await store.SubmitAsync(new Dfs.Shared.Commands.CreateUser("u-sysadmin", "sysadmin", "h", "s", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.CreateUser("u-org-owner", "orgowner", "h", "s", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetGrant("gr-sysadmin", BuiltInRoles.AdminId, SubjectType.User, "u-sysadmin", null, now));

        await store.SubmitAsync(new Dfs.Shared.Commands.CreateOrganization("org-priv", "Private Org", "priv", "org-root-priv", "u-org-owner", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetGrant("gr-owner", BuiltInRoles.OrgAdminId, SubjectType.User, "u-org-owner", "org-root-priv", now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetOrganizationMember("org-priv", "u-sysadmin", true, now));
        await store.SubmitAsync(new Dfs.Shared.Commands.SetGrant("gr-sysadmin-editor", BuiltInRoles.EditorId, SubjectType.User, "u-sysadmin", "org-root-priv", now));

        // System-level platform governance remains allowed
        Assert.True((await authorizer.AuthorizeAsync("u-sysadmin", Permission.UserManage, null)).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("u-sysadmin", Permission.OrgManage, null)).Allowed);

        // Explicit Editor role inside org is allowed
        Assert.True((await authorizer.AuthorizeAsync("u-sysadmin", Permission.ItemList, "org-root-priv")).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("u-sysadmin", Permission.FileWrite, "org-root-priv")).Allowed);

        // Org-admin / IAM management inside org is DENIED for non-OrgAdmin System Admin
        Assert.False((await authorizer.AuthorizeAsync("u-sysadmin", Permission.OrgMemberManage, "org-root-priv")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("u-sysadmin", Permission.OrgWorkspaceManage, "org-root-priv")).Allowed);
        Assert.False((await authorizer.AuthorizeAsync("u-sysadmin", Permission.ItemShare, "org-root-priv")).Allowed);

        // Org owner still has full OrgAdmin permissions
        Assert.True((await authorizer.AuthorizeAsync("u-org-owner", Permission.OrgMemberManage, "org-root-priv")).Allowed);
        Assert.True((await authorizer.AuthorizeAsync("u-org-owner", Permission.ItemShare, "org-root-priv")).Allowed);
    }
}
