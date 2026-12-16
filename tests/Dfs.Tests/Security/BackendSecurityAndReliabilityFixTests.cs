using System.Net.Sockets;
using Dfs.Client.Core;
using Dfs.Consensus;
using Dfs.DataServer.Config;
using Dfs.DataServer.Hosting;
using Dfs.DataServer.Storage;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;

namespace Dfs.Tests.Security;

public sealed class BackendSecurityAndReliabilityFixTests : IAsyncDisposable
{
    private const string TokenKey = "sec-fix-test-token-key-1234567890";
    private const string AdminPassword = "AdminPassword123!";
    private readonly string _tempDir;
    private readonly List<IAsyncDisposable> _disposables = [];

    public BackendSecurityAndReliabilityFixTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "dfs-sec-fixes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    private MetadataServerConfig CreateMetaConfig(string subDir) => new(
        NodeRole: "metadata",
        NodeId: "m1",
        ListenPort: 0,
        AdvertiseHost: "127.0.0.1",
        MetadataEndpoints: ["127.0.0.1:7000"],
        DataDir: Path.Combine(_tempDir, subDir),
        TokenKey: TokenKey,
        AdminUser: "admin",
        AdminPassword: AdminPassword);

    private async Task<MetadataServerHost> StartMetaHostAsync(string subDir = "meta", TimeProvider? timeProvider = null)
    {
        var config = CreateMetaConfig(subDir);
        Directory.CreateDirectory(config.DataDir);
        var host = new MetadataServerHost(config, store: null, authorizer: null, timeProvider: timeProvider);
        _disposables.Add(host);
        await host.StartAsync();
        return host;
    }

    private async Task<DfsClient> LoginAsync(MetadataServerHost host, string username, string password)
    {
        var client = new DfsClient([$"127.0.0.1:{host.BoundPort}"]);
        _disposables.Add(client);
        await client.LoginAsync(username, password);
        return client;
    }

    private static async Task<(TcpClient Client, NetworkStream Stream)> ConnectAsync(int port, NodeType nodeType, string nodeId = "test-peer")
    {
        var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        var stream = client.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(nodeId, ProtocolConstants.CurrentProtocolVersion, nodeType));
        return (client, stream);
    }

    private static async Task<ErrorResponse> ReadErrorAsync(NetworkStream stream)
    {
        var raw = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(raw);
        Assert.Equal(MessageType.Error, raw.Type);
        return FrameSerialization.DeserializeJson<ErrorResponse>(raw.Payload);
    }

    [Fact]
    public async Task DataServer_DeleteChunkAndCopyChunk_RejectWrongNodeTypeAndMissingToken()
    {
        var dataDir = Path.Combine(_tempDir, "ds1");
        var storage = new ChunkStorage(dataDir);
        var config = new DataServerConfig(
            NodeRole: "data",
            NodeId: "ds-1",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: ["127.0.0.1:7000"],
            DataDir: dataDir,
            TokenKey: TokenKey);
        var dsHost = new DataServerHost(config, storage);
        _disposables.Add(dsHost);
        await dsHost.StartAsync();

        await storage.WriteChunkAsync("c-auth-1", "secret"u8.ToArray());
        var signer = new DataTokenSigner(TokenKey);

        // 1. DeleteChunk from NodeType.Client (wrong NodeType) -> Forbidden even with valid token
        {
            var (tcp, stream) = await ConnectAsync(dsHost.BoundPort, NodeType.Client);
            using (tcp)
            await using (stream)
            {
                var reqId = Guid.NewGuid().ToString("D");
                var ids = new ValueList<string>(["c-auth-1"]);
                await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteChunk,
                    new DeleteChunk(reqId, ids, signer.SignDelete(reqId, ids)));
                var err = await ReadErrorAsync(stream);
                Assert.Equal(ErrorCode.Forbidden, err.Code);
            }
        }

        // 2. DeleteChunk from NodeType.Metadata with missing/invalid token -> Forbidden
        {
            var (tcp, stream) = await ConnectAsync(dsHost.BoundPort, NodeType.Metadata);
            using (tcp)
            await using (stream)
            {
                var reqId = Guid.NewGuid().ToString("D");
                await FrameCodec.WriteMessageAsync(stream, MessageType.DeleteChunk,
                    new DeleteChunk(reqId, new ValueList<string>(["c-auth-1"]), Token: null));
                var err = await ReadErrorAsync(stream);
                Assert.Equal(ErrorCode.TokenInvalid, err.Code);
            }
        }

        // 3. CopyChunk from NodeType.Client (wrong NodeType) -> Forbidden
        {
            var (tcp, stream) = await ConnectAsync(dsHost.BoundPort, NodeType.Client);
            using (tcp)
            await using (stream)
            {
                var reqId = Guid.NewGuid().ToString("D");
                var tok = signer.SignCopy("c-auth-1", "127.0.0.1:9999", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
                await FrameCodec.WriteMessageAsync(stream, MessageType.CopyChunk,
                    new CopyChunk(reqId, "c-auth-1", "127.0.0.1:9999", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", tok));
                var err = await ReadErrorAsync(stream);
                Assert.Equal(ErrorCode.Forbidden, err.Code);
            }
        }

        // 4. CopyChunk from NodeType.Metadata with bad token -> Forbidden
        {
            var (tcp, stream) = await ConnectAsync(dsHost.BoundPort, NodeType.Metadata);
            using (tcp)
            await using (stream)
            {
                var reqId = Guid.NewGuid().ToString("D");
                await FrameCodec.WriteMessageAsync(stream, MessageType.CopyChunk,
                    new CopyChunk(reqId, "c-auth-1", "127.0.0.1:9999", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "invalid-token"));
                var err = await ReadErrorAsync(stream);
                Assert.Equal(ErrorCode.TokenInvalid, err.Code);
            }
        }
    }

    [Fact]
    public async Task MetadataServer_RegisterHeartbeatChunkReport_RejectWrongNodeTypeAndBadToken()
    {
        var host = await StartMetaHostAsync("meta-node-auth");
        var verifier = new DataTokenVerifier(TokenKey);
        var validToken = verifier.CreateNodeToken("ds-1");

        // 1. Register from NodeType.Client with valid token -> Forbidden
        {
            var (tcp, stream) = await ConnectAsync(host.BoundPort, NodeType.Client);
            using (tcp)
            await using (stream)
            {
                await FrameCodec.WriteMessageAsync(stream, MessageType.Register,
                    new Register(Guid.NewGuid().ToString("D"), "ds-1", "127.0.0.1:7101", 1000, 900, validToken));
                Assert.Equal(ErrorCode.Forbidden, (await ReadErrorAsync(stream)).Code);
            }
        }

        // 2. Register from NodeType.Data without token -> Forbidden
        {
            var (tcp, stream) = await ConnectAsync(host.BoundPort, NodeType.Data);
            using (tcp)
            await using (stream)
            {
                await FrameCodec.WriteMessageAsync(stream, MessageType.Register,
                    new Register(Guid.NewGuid().ToString("D"), "ds-1", "127.0.0.1:7101", 1000, 900, Token: null));
                Assert.Equal(ErrorCode.TokenInvalid, (await ReadErrorAsync(stream)).Code);
            }
        }

        // 3. Valid Register, then Heartbeat & ChunkReport with wrong node token / wrong NodeType -> Forbidden
        {
            var (tcp, stream) = await ConnectAsync(host.BoundPort, NodeType.Data);
            using (tcp)
            await using (stream)
            {
                await FrameCodec.WriteMessageAsync(stream, MessageType.Register,
                    new Register(Guid.NewGuid().ToString("D"), "ds-1", "127.0.0.1:7101", 1000, 900, validToken));
                var regResp = await FrameCodec.ReadMessageAsync<RegisterResponse>(stream, MessageType.RegisterResponse);
                Assert.NotNull(regResp);

                // Heartbeat with token minted for a different nodeId -> Forbidden
                await FrameCodec.WriteMessageAsync(stream, MessageType.Heartbeat,
                    new Heartbeat(Guid.NewGuid().ToString("D"), "ds-1", 800, 0, verifier.CreateNodeToken("ds-other")));
                Assert.Equal(ErrorCode.TokenInvalid, (await ReadErrorAsync(stream)).Code);

                // ChunkReport without token -> TokenInvalid
                await FrameCodec.WriteMessageAsync(stream, MessageType.ChunkReport,
                    new ChunkReport(Guid.NewGuid().ToString("D"), "ds-1", new ValueList<ChunkInfo>([]), Token: null));
                Assert.Equal(ErrorCode.TokenInvalid, (await ReadErrorAsync(stream)).Code);
            }
        }
    }

    [Fact]
    public async Task DeleteOrganization_CleansUpSubtreeRecursively_AndDuplicateSlugIsBlocked()
    {
        var host = await StartMetaHostAsync("meta-org-del");
        var admin = await LoginAsync(host, "admin", AdminPassword);
        await admin.CreateUserAsync("alice", "Password123!");
        var alice = await LoginAsync(host, "alice", "Password123!");

        var org = await alice.CreateOrganizationAsync("Acme Corp", "acme");
        await alice.CreateFolderAsync("/orgs/acme/docs");
        await alice.CreateFolderAsync("/orgs/acme/docs/nested");

        // Duplicate slug while org exists must be rejected
        var dupEx = await Assert.ThrowsAsync<DfsException>(() => alice.CreateOrganizationAsync("Acme Duplicate", "acme"));
        Assert.Equal(ErrorCode.AlreadyExists, dupEx.Code);

        // Delete organization must recursively delete /orgs/acme and its nested folders
        await alice.DeleteOrganizationAsync(org.Id);
        Assert.Null(await host.Store.FindItemByPathAsync("/orgs/acme"));
        Assert.Null(await host.Store.FindItemByPathAsync("/orgs/acme/docs"));
        Assert.Null(await host.Store.FindItemByPathAsync("/orgs/acme/docs/nested"));
        Assert.Null(await host.Store.FindOrganizationBySlugAsync("acme"));
    }

    [Fact]
    public async Task CommandCodec_AndStore_SupportSetWorkspaceQuotaAndMarkDataServersDead()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var quotaCmd = new SetWorkspaceQuota("u-1", 512L * 1024 * 1024, now);
        Assert.True(CommandCodec.IsSupported(quotaCmd));
        var roundTripQuota = Assert.IsType<SetWorkspaceQuota>(CommandCodec.Deserialize(CommandCodec.Serialize(quotaCmd)));
        Assert.Equal("u-1", roundTripQuota.UserId);
        Assert.Equal(512L * 1024 * 1024, roundTripQuota.QuotaLimitBytes);

        var deadCmd = new MarkDataServersDead(new ValueList<string>(["ds-1", "ds-2"]), now);
        Assert.True(CommandCodec.IsSupported(deadCmd));
        var roundTripDead = Assert.IsType<MarkDataServersDead>(CommandCodec.Deserialize(CommandCodec.Serialize(deadCmd)));
        Assert.Equal(["ds-1", "ds-2"], roundTripDead.NodeIds);

        // Verify MetadataStore applies MarkDataServersDead deterministically
        var storeDir = Path.Combine(_tempDir, "store-dead");
        Directory.CreateDirectory(storeDir);
        using var store = new MetadataStore(Path.Combine(storeDir, "op.log"), Path.Combine(storeDir, "meta.db"));
        Assert.True((await store.SubmitAsync(new RegisterDataServer("ds-1", "127.0.0.1:7101", 1000, 900, now))).Success);
        Assert.True((await store.SubmitAsync(new MarkDataServersDead(new ValueList<string>(["ds-1"]), now.AddSeconds(15)))).Success);
        var servers = await store.ListDataServersAsync();
        Assert.Single(servers);
        Assert.Equal(DataServerStatus.Dead, servers[0].Status);
    }

    [Fact]
    public async Task UpdateRole_AndCreateRole_BlockOrgAdminWithoutRoleManage()
    {
        var host = await StartMetaHostAsync("meta-role-esc");
        var admin = await LoginAsync(host, "admin", AdminPassword);
        var customRole = await admin.CreateRoleAsync("CustomViewer", RoleScope.Item, [Permission.FileRead]);

        await admin.CreateUserAsync("orgowner", "Password123!");
        var orgOwner = await LoginAsync(host, "orgowner", "Password123!");
        await orgOwner.CreateOrganizationAsync("Org One", "orgone");

        // OrgAdmin does NOT have Permission.RoleManage, so creating or modifying global Item roles must be Forbidden
        var createEx = await Assert.ThrowsAsync<DfsException>(
            () => orgOwner.CreateRoleAsync("Escalated", RoleScope.Item, [Permission.FileWrite]));
        Assert.Equal(ErrorCode.Forbidden, createEx.Code);

        var updateEx = await Assert.ThrowsAsync<DfsException>(
            () => orgOwner.UpdateRoleAsync(customRole.Id, [Permission.ItemDelete, Permission.ItemShare]));
        Assert.Equal(ErrorCode.Forbidden, updateEx.Code);
    }

    [Fact]
    public async Task OrgGroupGrant_RejectsNonMemberGroups_AndBlocksAddingNonMembersLater()
    {
        var host = await StartMetaHostAsync("meta-org-group");
        var admin = await LoginAsync(host, "admin", AdminPassword);
        var aliceInfo = await admin.CreateUserAsync("alice", "Password123!");
        var bobInfo = await admin.CreateUserAsync("bob", "Password123!");
        var outsiderInfo = await admin.CreateUserAsync("outsider", "Password123!");

        var alice = await LoginAsync(host, "alice", "Password123!");
        var org = await alice.CreateOrganizationAsync("Beta Org", "beta");
        await alice.SetOrganizationMemberAsync(org.Id, bobInfo.Id, true);
        await alice.CreateFolderAsync("/orgs/beta/shared");

        // Group containing an outsider cannot be granted access to /orgs/beta/shared
        var mixedGroup = await alice.CreateGroupAsync("MixedGroup");
        await alice.SetGroupMemberAsync(mixedGroup.Id, outsiderInfo.Id, true);
        var grantEx = await Assert.ThrowsAsync<DfsException>(
            () => alice.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.Group, mixedGroup.Id, "/orgs/beta/shared"));
        Assert.Equal(ErrorCode.Forbidden, grantEx.Code);

        // Group with only org members succeeds, then adding an outsider to that group must be blocked
        var orgGroup = await alice.CreateGroupAsync("OrgOnlyGroup");
        await alice.SetGroupMemberAsync(orgGroup.Id, bobInfo.Id, true);
        var grant = await alice.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.Group, orgGroup.Id, "/orgs/beta/shared");
        Assert.NotNull(grant);

        var addOutsiderEx = await Assert.ThrowsAsync<DfsException>(
            () => alice.SetGroupMemberAsync(orgGroup.Id, outsiderInfo.Id, true));
        Assert.Equal(ErrorCode.Forbidden, addOutsiderEx.Code);
    }

    [Fact]
    public async Task CommitUpload_PrefersAliveServerOverDeadServerWithSameAddress()
    {
        var storeDir = Path.Combine(_tempDir, "store-commit");
        Directory.CreateDirectory(storeDir);
        using var store = new MetadataStore(Path.Combine(storeDir, "op.log"), Path.Combine(storeDir, "meta.db"));
        await new SessionService(store).BootstrapAdminAsync("admin", AdminPassword);
        var t0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        // Register ds-old at 127.0.0.1:7200 and mark it Dead
        Assert.True((await store.SubmitAsync(new RegisterDataServer("ds-old", "127.0.0.1:7200", 10_000, 9_000, t0))).Success);
        Assert.True((await store.SubmitAsync(new MarkDataServersDead(new ValueList<string>(["ds-old"]), t0.AddSeconds(10)))).Success);

        // Register ds-new at the same address 127.0.0.1:7200 (Alive)
        Assert.True((await store.SubmitAsync(new RegisterDataServer("ds-new", "127.0.0.1:7200", 10_000, 9_000, t0.AddSeconds(20)))).Success);

        var planned = new ValueList<PlannedChunk>([new PlannedChunk(0, "c-pref-1", new ValueList<string>(["127.0.0.1:7200"]))]);
        Assert.True((await store.SubmitAsync(new BeginUpload("up-1", "item-1", "root", "f.bin", "u-bootstrap-admin", 100, 0, 100, planned, t0.AddSeconds(21)))).Success);
        var checksums = new ValueList<ChecksumInfo>([new ChecksumInfo("c-pref-1", 100, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]);
        Assert.True((await store.SubmitAsync(new Dfs.Shared.Commands.CommitUpload("up-1", checksums, KeepVersions: 3, t0.AddSeconds(22)))).Success);

        var locs = await store.GetVersionChunkLocationsAsync("item-1", 1);
        Assert.Single(locs);
        Assert.Equal(["ds-new"], locs[0].ServerIds);
    }

    [Fact]
    public async Task ChunkStorage_GetFreeBytesAsync_SubtractsStoredBytesUnderConfiguredCapacity()
    {
        var dir = Path.Combine(_tempDir, "storage-cap");
        const long cap = 100_000;
        using var storage = new ChunkStorage(dir, configuredCapacity: cap);

        var before = await storage.GetFreeBytesAsync();
        Assert.Equal(cap, before);

        await storage.WriteChunkAsync("c-cap-1", new byte[12_345]);
        var after = await storage.GetFreeBytesAsync();
        Assert.Equal(cap - 12_345, after);
    }

    [Fact]
    public async Task NamespaceHandler_MoveAsync_BlocksNonAdminCrossOrgMove()
    {
        var host = await StartMetaHostAsync("meta-cross-org");
        var admin = await LoginAsync(host, "admin", AdminPassword);
        await admin.CreateUserAsync("alice", "Password123!");
        var alice = await LoginAsync(host, "alice", "Password123!");

        await alice.CreateOrganizationAsync("Org Alpha", "alpha");
        await alice.CreateOrganizationAsync("Org Beta", "beta");
        await alice.CreateFolderAsync("/orgs/alpha/secret");

        var moveEx = await Assert.ThrowsAsync<DfsException>(
            () => alice.MoveAsync("/orgs/alpha/secret", "/orgs/beta"));
        Assert.Equal(ErrorCode.Forbidden, moveEx.Code);
    }

    [Fact]
    public async Task SessionService_BootstrapAdminAsync_IncludesOrgManagePermission()
    {
        var storeDir = Path.Combine(_tempDir, "store-bootstrap");
        Directory.CreateDirectory(storeDir);
        using var store = new MetadataStore(Path.Combine(storeDir, "op.log"), Path.Combine(storeDir, "meta.db"));
        var sessions = new SessionService(store);
        await sessions.BootstrapAdminAsync("admin", AdminPassword);

        var adminRole = (await store.ListRolesAsync()).Single(r => r.Id == BuiltInRoles.AdminId);
        Assert.Contains(Permission.OrgManage, adminRole.Permissions);
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            try { await _disposables[i].DisposeAsync(); } catch { }
        }
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
