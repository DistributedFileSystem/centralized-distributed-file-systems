using System.Net.Sockets;
using Dfs.Client.Core;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Tests.Metadata;

public sealed class RoleEditorTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "dfs-role-editor-" + Guid.NewGuid().ToString("N"));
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
    public async Task Admin_CreatesListsAndUpdatesCustomRole_OverTcp()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");

        var created = await admin.CreateRoleAsync("ProjectReviewer", RoleScope.Item,
            [Permission.ItemList, Permission.FileRead]);
        Assert.StartsWith("r-", created.Id);
        Assert.Equal("ProjectReviewer", created.Name);
        Assert.Equal(RoleScope.Item, created.Scope);
        Assert.False(created.BuiltIn);
        Assert.Equal(new[] { Permission.ItemList, Permission.FileRead }, created.Permissions);

        var listed = Assert.Single(await admin.ListRolesAsync(), role => role.Id == created.Id);
        Assert.Equal(created.Permissions.Order(), listed.Permissions.Order());

        var updated = await admin.UpdateRoleAsync(created.Id,
            [Permission.ItemList, Permission.FileRead, Permission.FileWrite]);
        Assert.Equal(created.Id, updated.Id);
        Assert.Contains(Permission.FileWrite, updated.Permissions);
        Assert.Equal(updated.Permissions.Order(),
            (await admin.ListRolesAsync()).Single(role => role.Id == created.Id).Permissions.Order());

        var systemRole = await admin.CreateRoleAsync("AuditReader", RoleScope.System, [Permission.AuditView]);
        Assert.Equal(RoleScope.System, systemRole.Scope);
        Assert.Equal([Permission.AuditView], systemRole.Permissions);

        var audit = await host.Store.ListAuditAsync(null, null, null, 100);
        Assert.Contains(audit, entry => entry.Action == nameof(MessageType.CreateRole) &&
            entry.Target == created.Id && entry.Allowed);
        Assert.Contains(audit, entry => entry.Action == nameof(MessageType.UpdateRole) &&
            entry.Target == created.Id && entry.Allowed);
    }

    [Fact]
    public async Task RoleOperations_RequireRoleManage_AndActiveSession()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        var role = await admin.CreateRoleAsync("Reader", RoleScope.Item, [Permission.FileRead]);
        var createdUser = await new UserCredentialService(host.Store).CreateUserAsync(
            "u-reader", "reader", "password", DateTime.UtcNow);
        Assert.True(createdUser.Success);
        var reader = await LoginAsync(host, "reader", "password");

        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => reader.CreateRoleAsync("Denied", RoleScope.Item, [Permission.FileRead]))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => reader.ListRolesAsync())).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => reader.UpdateRoleAsync(role.Id, [Permission.ItemList]))).Code);

        var deniedAudit = await host.Store.ListAuditAsync(null, null, null, 100);
        Assert.Contains(deniedAudit, entry => entry.Action == nameof(MessageType.CreateRole) &&
            entry.Target == "Denied" && !entry.Allowed);
        Assert.Contains(deniedAudit, entry => entry.Action == nameof(MessageType.UpdateRole) &&
            entry.Target == role.Id && !entry.Allowed);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream,
            new Hello("hello-role", ProtocolConstants.CurrentProtocolVersion, NodeType.Client));
        await FrameCodec.WriteMessageAsync(stream, MessageType.ListRoles, new ListRoles("invalid-session", "missing"));
        var frame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(frame);
        Assert.Equal(MessageType.Error, frame.Type);
        Assert.Equal(ErrorCode.Unauthorized, FrameSerialization.DeserializeJson<ErrorResponse>(frame.Payload).Code);
    }

    [Fact]
    public async Task RoleOperations_RejectInvalidPermissionsAndBuiltInUpdates()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        var role = await admin.CreateRoleAsync("Reviewer", RoleScope.Item, [Permission.ItemList]);

        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateRoleAsync("Mixed", RoleScope.Item, [Permission.ItemList, Permission.RoleManage]))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateRoleAsync("DuplicatePermission", RoleScope.Item,
                [Permission.FileRead, Permission.FileRead]))).Code);
        Assert.Equal(ErrorCode.AlreadyExists, (await Assert.ThrowsAsync<DfsException>(
            () => admin.CreateRoleAsync("Reviewer", RoleScope.Item, [Permission.FileRead]))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.UpdateRoleAsync(role.Id, [Permission.RoleManage]))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.UpdateRoleAsync("", [Permission.FileRead]))).Code);
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(
            () => admin.UpdateRoleAsync("   ", [Permission.FileRead]))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(
            () => admin.UpdateRoleAsync(BuiltInRoles.ViewerId, [Permission.FileWrite]))).Code);
        Assert.Contains(await host.Store.ListAuditAsync(null, null, null, 100), entry =>
            entry.Action == nameof(MessageType.UpdateRole) &&
            entry.Target == BuiltInRoles.ViewerId && !entry.Allowed);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(
            () => admin.UpdateRoleAsync("r-missing", [Permission.FileRead]))).Code);
    }

    private async Task<MetadataServerHost> StartHostAsync()
    {
        var config = new MetadataServerConfig(
            NodeRole: "metadata", NodeId: "m-role-test", ListenPort: 0,
            AdvertiseHost: "127.0.0.1", MetadataEndpoints: ["127.0.0.1:0"],
            DataDir: _dataDir, TokenKey: "test-role-token-key-0123456789abcdef",
            AdminUser: "admin", AdminPassword: "AdminPassword123!");
        _host = new MetadataServerHost(config);
        await _host.StartAsync();
        return _host;
    }

    private async Task<DfsClient> LoginAsync(MetadataServerHost host, string username, string password)
    {
        var client = new DfsClient($"127.0.0.1:{host.BoundPort}");
        _clients.Add(client);
        await client.LoginAsync(username, password);
        return client;
    }
}
