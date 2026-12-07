using Dfs.Client.Core;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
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
