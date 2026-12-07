using Dfs.Client.Core;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Tests.Metadata;

public sealed class AdminClientServerTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "dfs-admin-sdk-" + Guid.NewGuid().ToString("N"));
    private readonly List<DfsClient> _clients = new();
    private MetadataServerHost? _host;

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            await client.DisposeAsync();
        if (_host is not null)
            await _host.DisposeAsync();
        if (Directory.Exists(_dataDir))
            Directory.Delete(_dataDir, recursive: true);
    }

    [Fact]
    public async Task Admin_ManagesUsers_CreateListDisableAndResetPassword_OverTcp()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");

        var alice = await admin.CreateUserAsync("alice", "AlicePass1!");
        Assert.StartsWith("u-", alice.Id);
        Assert.Equal("alice", alice.Username);
        Assert.False(alice.Disabled);

        var users = await admin.ListUsersAsync();
        Assert.Contains(users, u => u.Id == alice.Id && u.Username == "alice");

        await admin.SetUserDisabledAsync(alice.Id, true);
        var disabledEx = await Assert.ThrowsAsync<DfsException>(() => LoginAsync(host, "alice", "AlicePass1!"));
        Assert.Equal(ErrorCode.Unauthorized, disabledEx.Code);

        await admin.SetUserDisabledAsync(alice.Id, false);
        await admin.ResetPasswordAsync(alice.Id, "AlicePass2!");

        var wrongPassEx = await Assert.ThrowsAsync<DfsException>(() => LoginAsync(host, "alice", "AlicePass1!"));
        Assert.Equal(ErrorCode.Unauthorized, wrongPassEx.Code);

        var aliceClient = await LoginAsync(host, "alice", "AlicePass2!");
        Assert.Equal("alice", aliceClient.CurrentUser?.Username);

        var audit = await host.Store.ListAuditAsync(null, null, null, 100);
        Assert.Contains(audit, e => e.Action == nameof(MessageType.CreateUser) && e.Allowed);
        Assert.Contains(audit, e => e.Action == nameof(MessageType.SetUserDisabled) && e.Target == alice.Id && e.Allowed);
        Assert.Contains(audit, e => e.Action == nameof(MessageType.ResetPassword) && e.Target == alice.Id && e.Allowed);
    }

    [Fact]
    public async Task Admin_ManagesGroupsAndGrants_AndEnforcesPermissions_OverTcp()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");

        var bob = await admin.CreateUserAsync("bob", "BobPass1!");
        var group = await admin.CreateGroupAsync("engineering");
        Assert.StartsWith("g-", group.Id);
        Assert.Equal("engineering", group.Name);

        await admin.SetGroupMemberAsync(group.Id, bob.Id, true);
        var listedGroup = Assert.Single(await admin.ListGroupsAsync(), g => g.Id == group.Id);
        Assert.Contains(bob.Id, listedGroup.MemberIds);

        await admin.CreateFolderAsync("/team");
        var itemGrant = await admin.CreateGrantAsync(BuiltInRoles.EditorId, SubjectType.Group, group.Id, "/team");
        Assert.StartsWith("gr-", itemGrant.Id);
        Assert.Equal("/team", itemGrant.Path);

        var teamGrants = await admin.ListGrantsAsync(path: "/team");
        Assert.Contains(teamGrants, g => g.Id == itemGrant.Id);

        var bobClient = await LoginAsync(host, "bob", "BobPass1!");
        await bobClient.CreateFolderAsync("/team/docs");

        var systemGrant = await admin.CreateGrantAsync(BuiltInRoles.AuditorId, SubjectType.User, bob.Id);
        Assert.Null(systemGrant.Path);
        Assert.Single(await admin.ListGrantsAsync(subjectId: bob.Id), g => g.Id == systemGrant.Id);

        await admin.RevokeGrantAsync(itemGrant.Id);
        Assert.DoesNotContain(await admin.ListGrantsAsync(path: "/team"), g => g.Id == itemGrant.Id);

        var forbiddenAfterRevoke = await Assert.ThrowsAsync<DfsException>(() => bobClient.CreateFolderAsync("/team/more"));
        Assert.Equal(ErrorCode.Forbidden, forbiddenAfterRevoke.Code);

        await admin.SetGroupMemberAsync(group.Id, bob.Id, false);
        listedGroup = Assert.Single(await admin.ListGroupsAsync(), g => g.Id == group.Id);
        Assert.DoesNotContain(bob.Id, listedGroup.MemberIds);
    }

    [Fact]
    public async Task NonAdmin_IsForbidden_AndInvalidRequestsReturnExpectedErrors()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        await admin.CreateUserAsync("viewer", "ViewerPass1!");
        var viewer = await LoginAsync(host, "viewer", "ViewerPass1!");

        Assert.Equal(ErrorCode.Forbidden,
            (await Assert.ThrowsAsync<DfsException>(() => viewer.CreateUserAsync("x", "Pass1!"))).Code);
        Assert.Equal(ErrorCode.Forbidden,
            (await Assert.ThrowsAsync<DfsException>(() => viewer.ListUsersAsync())).Code);
        Assert.Equal(ErrorCode.Forbidden,
            (await Assert.ThrowsAsync<DfsException>(() => viewer.CreateGroupAsync("g"))).Code);
        Assert.Equal(ErrorCode.Forbidden,
            (await Assert.ThrowsAsync<DfsException>(() => viewer.ListGrantsAsync())).Code);

        Assert.Equal(ErrorCode.BadRequest,
            (await Assert.ThrowsAsync<DfsException>(() => admin.CreateUserAsync("", "Pass1!"))).Code);
        Assert.Equal(ErrorCode.NotFound,
            (await Assert.ThrowsAsync<DfsException>(() =>
                admin.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, "u-missing", "/missing"))).Code);
        Assert.Equal(ErrorCode.NotFound,
            (await Assert.ThrowsAsync<DfsException>(() => admin.RevokeGrantAsync("gr-missing"))).Code);
    }

    private async Task<MetadataServerHost> StartHostAsync()
    {
        var config = new MetadataServerConfig(
            NodeRole: "metadata", NodeId: "meta-admin-test", ListenPort: 0,
            AdvertiseHost: "127.0.0.1", MetadataEndpoints: ["127.0.0.1:0"],
            DataDir: _dataDir, TokenKey: "0123456789abcdef0123456789abcdef",
            AdminUser: "admin", AdminPassword: "AdminPassword123!");
        _host = new MetadataServerHost(config);
        await _host.StartAsync();
        return _host;
    }

    private async Task<DfsClient> LoginAsync(MetadataServerHost host, string username, string password)
    {
        var client = new DfsClient($"127.0.0.1:{host.BoundPort}");
        _clients.Add(client);
        await client.ConnectAsync();
        await client.LoginAsync(username, password);
        return client;
    }
}
