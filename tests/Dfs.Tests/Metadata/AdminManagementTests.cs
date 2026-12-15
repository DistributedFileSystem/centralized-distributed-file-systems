using System.Net.Sockets;
using Dfs.Client.Core;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Framing;
using Dfs.Shared.Commands;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Tests.Metadata;

public sealed class AdminManagementTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "dfs-admin-management-" + Guid.NewGuid().ToString("N"));
    private readonly List<DfsClient> _clients = [];
    private MetadataServerHost? _host;

    [Fact]
    public async Task Admin_ManagesUsersGroupsAndGrants_OverTcp()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");

        var alice = await admin.CreateUserAsync("alice", "OldPassword123!");
        Assert.StartsWith("u-", alice.Id);
        Assert.Empty(alice.GroupIds);
        Assert.Contains(await admin.ListUsersAsync(), u => u.Id == alice.Id && !u.Disabled);
        Assert.NotNull(await LoginAsync("alice", "OldPassword123!"));

        await admin.ResetPasswordAsync(alice.Id, "NewPassword456!");
        await AssertLoginFailsAsync("alice", "OldPassword123!");
        var aliceClient = await LoginAsync("alice", "NewPassword456!");
        await admin.SetUserDisabledAsync(alice.Id, true);
        await AssertLoginFailsAsync("alice", "NewPassword456!");
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(() => aliceClient.ListDirAsync("/"))).Code);
        await admin.SetUserDisabledAsync(alice.Id, false);
        var activeAlice = await LoginAsync("alice", "NewPassword456!");

        await admin.CreateFolderAsync("/team");
        var group = await admin.CreateGroupAsync("Engineers");
        Assert.Contains(await admin.ListGroupsAsync(), g => g.Id == group.Id);
        await admin.SetGroupMemberAsync(group.Id, alice.Id, true);
        Assert.Contains(group.Id, (await admin.ListUsersAsync()).Single(u => u.Id == alice.Id).GroupIds);
        Assert.Contains(alice.Id, (await admin.ListGroupsAsync()).Single(g => g.Id == group.Id).MemberIds);

        var itemGrant = await admin.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.Group, group.Id, "/team");
        Assert.Equal("/team", itemGrant.Path);
        Assert.Contains(await admin.ListGrantsAsync("/team"), g => g.Id == itemGrant.Id);
        await activeAlice.ListDirAsync("/team");
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => activeAlice.CreateFolderAsync("/team/child"))).Code);

        var systemGrant = await admin.CreateGrantAsync(BuiltInRoles.AuditorId, SubjectType.User, alice.Id);
        Assert.Contains(await admin.ListGrantsAsync(subjectId: alice.Id), g => g.Id == systemGrant.Id);
        await admin.RevokeGrantAsync(systemGrant.Id);
        await admin.RevokeGrantAsync(itemGrant.Id);
        Assert.DoesNotContain(await admin.ListGrantsAsync("/team"), g => g.Id == itemGrant.Id);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => activeAlice.ListDirAsync("/team"))).Code);
        await admin.SetGroupMemberAsync(group.Id, alice.Id, false);
        Assert.DoesNotContain(group.Id, (await admin.ListUsersAsync()).Single(u => u.Id == alice.Id).GroupIds);

        var audit = await host.Store.ListAuditAsync(null, null, null, 100);
        foreach (var action in new[] { "CreateUser", "ResetPassword", "SetUserDisabled", "CreateGroup", "SetGroupMember", "CreateGrant", "RevokeGrant" })
            Assert.Contains(audit, entry => entry.Action == action && entry.Allowed);

        var config = host.Config;
        using var replayed = new MetadataStore(config.OpLogPath, Path.Combine(_dataDir, "replayed-admin.db"));
        var replayedAlice = await replayed.FindUserByNameAsync("alice");
        Assert.NotNull(replayedAlice);
        Assert.True(PasswordHasher.VerifyPassword("NewPassword456!", replayedAlice.PasswordHash, replayedAlice.Salt));
    }

    [Fact]
    public async Task AdminOperations_EnforceSystemAndItemPermissions()
    {
        await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var alice = await admin.CreateUserAsync("alice", "Password123!");
        var bob = await admin.CreateUserAsync("bob", "Password123!");
        await admin.CreateFolderAsync("/shared");
        var aliceClient = await LoginAsync("alice", "Password123!");

        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => aliceClient.ListUsersAsync())).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => aliceClient.CreateGroupAsync("Denied"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.CreateGrantAsync(BuiltInRoles.AuditorId, SubjectType.User, bob.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.ListGrantsAsync("/shared"))).Code);

        var ownerGrant = await admin.CreateGrantAsync(BuiltInRoles.OwnerId, SubjectType.User, alice.Id, "/shared");
        var bobGrant = await aliceClient.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, bob.Id, "/shared");
        Assert.Contains(await aliceClient.ListGrantsAsync("/shared"), g => g.Id == bobGrant.Id);
        await aliceClient.RevokeGrantAsync(bobGrant.Id);
        var bootstrapGrant = Assert.Single(await admin.ListGrantsAsync());
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.RevokeGrantAsync(bootstrapGrant.Id))).Code);

        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, bob.Id, "/"))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.RevokeGrantAsync("gr-missing"))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.ResetPasswordAsync(bob.Id, ""))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.ResetPasswordAsync("u-missing", "new-password"))).Code);
        Assert.Equal(ErrorCode.AlreadyExists, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateUserAsync("alice", "Password123!"))).Code);

        var audit = await _host!.Store.ListAuditAsync(null, null, null, 100);
        Assert.Contains(audit, entry => entry.Action == "CreateGroup" && !entry.Allowed);
        Assert.Contains(audit, entry => entry.Action == "CreateGrant" && !entry.Allowed);
        Assert.Contains(audit, entry => entry.Action == "RevokeGrant" && !entry.Allowed);
        Assert.Equal("/shared", ownerGrant.Path);
    }

    [Fact]
    public async Task ResetPassword_RevokesOnlyTargetSessions_AndFailedResetDoesNotRevoke()
    {
        await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var alice = await admin.CreateUserAsync("alice", "OldPassword123!");
        var bob = await admin.CreateUserAsync("bob", "Password123!");
        var aliceOne = await LoginAsync("alice", "OldPassword123!");
        var aliceTwo = await LoginAsync("alice", "OldPassword123!");
        var bobClient = await LoginAsync("bob", "Password123!");

        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.ResetPasswordAsync("u-missing", "NewPassword123!"))).Code);
        Assert.NotNull(await _host!.Store.FindSessionAsync((await aliceOne.LoginAsync("alice", "OldPassword123!")).Session));

        await admin.ResetPasswordAsync(alice.Id, "NewPassword123!");
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(
            () => aliceOne.ListDirAsync("/"))).Code);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(
            () => aliceTwo.ListDirAsync("/"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => bobClient.ListDirAsync("/"))).Code);
        Assert.NotNull(await _host.Store.FindUserByIdAsync(bob.Id));
        await AssertLoginFailsAsync("alice", "OldPassword123!");
        Assert.NotNull(await LoginAsync("alice", "NewPassword123!"));
        Assert.NotEmpty(await admin.ListUsersAsync());
    }

    [Fact]
    public async Task AdminResettingOwnPassword_RevokesOwnSession_AndKeepsAuditEntry()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var actor = await host.Store.FindUserByNameAsync("admin");
        Assert.NotNull(actor);
        await admin.ResetPasswordAsync(actor.Id, "ReplacementPassword123!");
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(
            () => admin.ListUsersAsync())).Code);
        Assert.Contains(await host.Store.ListAuditAsync(null, null, null, 100), entry =>
            entry.UserId == actor.Id && entry.Action == "ResetPassword" && entry.Allowed);
        Assert.NotNull(await LoginAsync("admin", "ReplacementPassword123!"));
    }

    [Fact]
    public async Task DelegatedUserManager_CannotResetOrDisableSystemGrantedUsers()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var adminUser = await host.Store.FindUserByNameAsync("admin");
        Assert.NotNull(adminUser);
        var manager = await admin.CreateUserAsync("manager", "ManagerPassword123!");
        var protectedUser = await admin.CreateUserAsync("auditor", "AuditorPassword123!");
        var ordinaryUser = await admin.CreateUserAsync("ordinary", "OrdinaryPassword123!");
        var managerRole = await admin.CreateRoleAsync("User managers", RoleScope.System, [Permission.UserManage]);
        await admin.CreateGrantAsync(managerRole.Id, SubjectType.User, manager.Id);
        var privilegedGroup = await admin.CreateGroupAsync("Auditors");
        await admin.CreateGrantAsync(BuiltInRoles.AuditorId, SubjectType.Group, privilegedGroup.Id);
        await admin.SetGroupMemberAsync(privilegedGroup.Id, protectedUser.Id, true);
        var managerClient = await LoginAsync("manager", "ManagerPassword123!");

        foreach (var targetId in new[] { adminUser.Id, protectedUser.Id })
        {
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
                () => managerClient.ResetPasswordAsync(targetId, "StolenPassword123!"))).Code);
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
                () => managerClient.SetUserDisabledAsync(targetId, true))).Code);
        }

        var unchangedAdmin = await host.Store.FindUserByIdAsync(adminUser.Id);
        Assert.NotNull(unchangedAdmin);
        Assert.Equal(adminUser.PasswordHash, unchangedAdmin.PasswordHash);
        Assert.Equal(adminUser.Salt, unchangedAdmin.Salt);
        Assert.False(unchangedAdmin.Disabled);
        var unchangedAuditor = await host.Store.FindUserByIdAsync(protectedUser.Id);
        Assert.NotNull(unchangedAuditor);
        Assert.False(unchangedAuditor.Disabled);
        await AssertLoginFailsAsync("auditor", "StolenPassword123!");
        Assert.NotNull(await LoginAsync("admin", "AdminPassword123!"));
        Assert.NotNull(await LoginAsync("auditor", "AuditorPassword123!"));

        await managerClient.ResetPasswordAsync(ordinaryUser.Id, "UpdatedPassword123!");
        await managerClient.SetUserDisabledAsync(ordinaryUser.Id, true);
        Assert.True((await host.Store.FindUserByIdAsync(ordinaryUser.Id))!.Disabled);
    }

    [Fact]
    public async Task DelegatedManagers_CannotEscalateSystemPrivileges_OverTcpOrRawProtocol()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var alice = await admin.CreateUserAsync("alice", "Password123!");
        var bob = await admin.CreateUserAsync("bob", "Password123!");
        var managerRole = await admin.CreateRoleAsync("Delegated managers", RoleScope.System,
            [Permission.RoleManage, Permission.GroupManage]);
        await admin.CreateGrantAsync(managerRole.Id, SubjectType.User, alice.Id);
        var privileged = await admin.CreateGroupAsync("Privileged");
        var adminGrant = await admin.CreateGrantAsync(BuiltInRoles.AdminId, SubjectType.Group, privileged.Id);
        var aliceClient = await LoginAsync("alice", "Password123!");
        var ownGroup = await aliceClient.CreateGroupAsync("Ordinary");
        var itemRole = await aliceClient.CreateRoleAsync("Ordinary viewer", RoleScope.Item, [Permission.ItemList]);
        Assert.NotNull(itemRole);

        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.CreateGrantAsync(BuiltInRoles.AdminId, SubjectType.User, alice.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.CreateGrantAsync(BuiltInRoles.AdminId, SubjectType.User, bob.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.CreateGrantAsync(BuiltInRoles.AdminId, SubjectType.Group, ownGroup.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.SetGroupMemberAsync(privileged.Id, alice.Id, true))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.SetGroupMemberAsync(privileged.Id, bob.Id, true))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.RevokeGrantAsync(adminGrant.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.DeleteGroupAsync(privileged.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.CreateRoleAsync("Escalated", RoleScope.System, [Permission.UserManage]))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => aliceClient.UpdateRoleAsync(managerRole.Id, [Permission.UserManage]))).Code);

        var session = (await aliceClient.LoginAsync("alice", "Password123!")).Session;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream,
            new Hello("hello-admin", ProtocolConstants.CurrentProtocolVersion, NodeType.Client));
        await FrameCodec.WriteMessageAsync(stream, MessageType.CreateGrant,
            new CreateGrant("raw-escalation", session, BuiltInRoles.AdminId, SubjectType.User, alice.Id));
        var rawResponse = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(rawResponse);
        Assert.Equal(MessageType.Error, rawResponse.Type);
        Assert.Equal(ErrorCode.Forbidden, FrameSerialization.DeserializeJson<ErrorResponse>(rawResponse.Payload).Code);

        Assert.DoesNotContain(await admin.ListGrantsAsync(subjectId: alice.Id), g => g.RoleId == BuiltInRoles.AdminId);
        Assert.DoesNotContain(alice.Id, (await admin.ListGroupsAsync()).Single(g => g.Id == privileged.Id).MemberIds);
        Assert.DoesNotContain(bob.Id, (await admin.ListGroupsAsync()).Single(g => g.Id == privileged.Id).MemberIds);
        Assert.Contains(await admin.ListGrantsAsync(), g => g.Id == adminGrant.Id);
        await admin.SetGroupMemberAsync(privileged.Id, alice.Id, true);
        Assert.Contains(alice.Id, (await admin.ListGroupsAsync()).Single(g => g.Id == privileged.Id).MemberIds);
    }

    [Fact]
    public async Task DeleteGroup_RemovesMembershipAndGrants_AndReplaysDeterministically()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var alice = await admin.CreateUserAsync("alice", "Password123!");
        await admin.CreateFolderAsync("/shared");
        var group = await admin.CreateGroupAsync("Temporary");
        var emptyGroup = await admin.CreateGroupAsync("Empty");
        await admin.DeleteGroupAsync(emptyGroup.Id);
        await admin.SetGroupMemberAsync(group.Id, alice.Id, true);
        var grant = await admin.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.Group, group.Id, "/shared");
        await admin.DeleteGroupAsync(group.Id);

        Assert.DoesNotContain(await admin.ListGroupsAsync(), g => g.Id == group.Id);
        Assert.DoesNotContain(await admin.ListGroupsAsync(), g => g.Id == emptyGroup.Id);
        Assert.DoesNotContain(await admin.ListGrantsAsync("/shared"), g => g.Id == grant.Id);
        Assert.DoesNotContain(group.Id, (await admin.ListUsersAsync()).Single(u => u.Id == alice.Id).GroupIds);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.DeleteGroupAsync(group.Id))).Code);

        using var replayed = new MetadataStore(host.Config.OpLogPath, Path.Combine(_dataDir, "replayed-group.db"));
        Assert.DoesNotContain(await replayed.ListGroupsAsync(), g => g.Id == group.Id);
        Assert.DoesNotContain(await replayed.ListGroupsAsync(), g => g.Id == emptyGroup.Id);
        Assert.DoesNotContain(await replayed.ListGrantsAsync(null, null, false), g => g.Id == grant.Id);
    }

    [Fact]
    public async Task BuiltInRoles_AndInactiveSessions_AreEnforcedOverTcp()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        await admin.CreateFolderAsync("/team");
        var owner = await admin.CreateUserAsync("owner", "Password123!");
        var editor = await admin.CreateUserAsync("editor", "Password123!");
        var viewer = await admin.CreateUserAsync("viewer", "Password123!");
        var auditor = await admin.CreateUserAsync("auditor", "Password123!");
        await admin.CreateGrantAsync(BuiltInRoles.OwnerId, SubjectType.User, owner.Id, "/team");
        await admin.CreateGrantAsync(BuiltInRoles.EditorId, SubjectType.User, editor.Id, "/team");
        await admin.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, viewer.Id, "/team");
        await admin.CreateGrantAsync(BuiltInRoles.AuditorId, SubjectType.User, auditor.Id);
        var group = await admin.CreateGroupAsync("Regular group");
        var viewerGrant = (await admin.ListGrantsAsync("/team")).Single(g =>
            g.SubjectId == viewer.Id && g.RoleId == BuiltInRoles.ViewerId);
        var ownerClient = await LoginAsync("owner", "Password123!");
        var editorClient = await LoginAsync("editor", "Password123!");
        var viewerClient = await LoginAsync("viewer", "Password123!");
        var auditorClient = await LoginAsync("auditor", "Password123!");

        Assert.Empty(await viewerClient.ListDirAsync("/team"));
        var usersBefore = (await admin.ListUsersAsync()).Count;
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => viewerClient.CreateUserAsync("denied-user", "Password123!"))).Code);
        Assert.Equal(usersBefore, (await admin.ListUsersAsync()).Count);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => viewerClient.CreateFolderAsync("/team/denied"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => editorClient.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, viewer.Id, "/team"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => editorClient.RevokeGrantAsync(viewerGrant.Id))).Code);
        Assert.Contains(await admin.ListGrantsAsync("/team"), g => g.Id == viewerGrant.Id);
        Assert.NotNull(await editorClient.CreateFolderAsync("/team/editor-created"));
        Assert.NotNull(await ownerClient.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, auditor.Id, "/team"));
        Assert.NotNull(await auditorClient.ClusterStatusAsync());
        Assert.NotEmpty(await auditorClient.ListAuditAsync());
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => auditorClient.ListUsersAsync())).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => auditorClient.CreateGroupAsync("denied"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => auditorClient.SetUserDisabledAsync(editor.Id, true))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => ownerClient.ListUsersAsync())).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => ownerClient.CreateGroupAsync("owner-denied"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => viewerClient.CreateGrantAsync(BuiltInRoles.AdminId, SubjectType.User, viewer.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => viewerClient.SetGroupMemberAsync(group.Id, viewer.Id, true))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => viewerClient.DeleteGroupAsync(group.Id))).Code);
        Assert.DoesNotContain(viewer.Id, (await admin.ListGroupsAsync()).Single(g => g.Id == group.Id).MemberIds);
        Assert.DoesNotContain(await admin.ListGrantsAsync(subjectId: viewer.Id), g => g.RoleId == BuiltInRoles.AdminId);

        var revokedSession = (await viewerClient.LoginAsync("viewer", "Password123!")).Session;
        await viewerClient.LogoutAsync();
        Assert.Equal(ErrorCode.Unauthorized, await RawListUsersErrorAsync(host, revokedSession));

        var disabledSession = (await editorClient.LoginAsync("editor", "Password123!")).Session;
        await admin.SetUserDisabledAsync(editor.Id, true);
        Assert.Equal(ErrorCode.Unauthorized, await RawListUsersErrorAsync(host, disabledSession));

        var at = DateTime.UtcNow.AddMinutes(-2);
        var expiredToken = "expired-admin-integration-" + Guid.NewGuid().ToString("N");
        Assert.True((await host.Store.SubmitAsync(new CreateSession(expiredToken, owner.Id,
            at.AddMinutes(1), at))).Success);
        Assert.Equal(ErrorCode.Unauthorized, await RawListUsersErrorAsync(host, expiredToken));
        Assert.DoesNotContain(await admin.ListGroupsAsync(), group => group.Name == "denied");
        Assert.DoesNotContain(await admin.ListUsersAsync(), user => user.Username == "denied-user");
    }

    [Fact]
    public async Task AdminProtocol_ValidatesIdsSubjectAndScope_WithoutChangingGrants()
    {
        await StartHostAsync();
        var admin = await LoginAsync("admin", "AdminPassword123!");
        var user = await admin.CreateUserAsync("target", "Password123!");
        var group = await admin.CreateGroupAsync("Target group");
        await admin.CreateFolderAsync("/target");
        var before = (await admin.ListGrantsAsync()).Count;

        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.DeleteGroupAsync(""))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.DeleteGroupAsync("g-missing"))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.SetGroupMemberAsync(group.Id, "u-missing", true))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateGrantAsync("r-missing", SubjectType.User, user.Id))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, user.Id))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateGrantAsync(BuiltInRoles.AdminId, SubjectType.User, "u-missing"))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateGrantAsync(BuiltInRoles.ViewerId, (SubjectType)99, user.Id, "/target"))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.RevokeGrantAsync(""))).Code);
        Assert.Equal(before, (await admin.ListGrantsAsync()).Count);
        Assert.Empty((await admin.ListGroupsAsync()).Single(g => g.Id == group.Id).MemberIds);
    }

    private static async Task<ErrorCode> RawListUsersErrorAsync(MetadataServerHost host, string session)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream,
            new Hello("hello-session", ProtocolConstants.CurrentProtocolVersion, NodeType.Client));
        await FrameCodec.WriteMessageAsync(stream, MessageType.ListUsers,
            new ListUsers(Guid.NewGuid().ToString("D"), session));
        var frame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(frame);
        Assert.Equal(MessageType.Error, frame.Type);
        return FrameSerialization.DeserializeJson<ErrorResponse>(frame.Payload).Code;
    }

    private async Task<MetadataServerHost> StartHostAsync()
    {
        var config = new MetadataServerConfig("metadata", "m-admin-test", 0, "127.0.0.1", ["127.0.0.1:0"],
            _dataDir, "test-admin-token-key-0123456789abcdef", AdminUser: "admin", AdminPassword: "AdminPassword123!");
        _host = new MetadataServerHost(config);
        await _host.StartAsync();
        return _host;
    }

    private async Task<DfsClient> LoginAsync(string username, string password)
    {
        var client = new DfsClient($"127.0.0.1:{_host!.BoundPort}");
        _clients.Add(client);
        await client.LoginAsync(username, password);
        return client;
    }

    private async Task AssertLoginFailsAsync(string username, string password)
    {
        var client = new DfsClient($"127.0.0.1:{_host!.BoundPort}");
        _clients.Add(client);
        Assert.Equal(ErrorCode.Unauthorized, (await Assert.ThrowsAsync<DfsException>(
            () => client.LoginAsync(username, password))).Code);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            await client.DisposeAsync();
        if (_host is not null)
            await _host.DisposeAsync();
        if (Directory.Exists(_dataDir))
            Directory.Delete(_dataDir, recursive: true);
    }
}
