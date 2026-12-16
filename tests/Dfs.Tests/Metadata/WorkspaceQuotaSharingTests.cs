using System.Security.Cryptography;
using Dfs.Client.Core;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Consensus;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;
using CreateUserCommand = Dfs.Shared.Commands.CreateUser;
using CommandBeginUpload = Dfs.Shared.Commands.BeginUpload;
using CommandCommitUpload = Dfs.Shared.Commands.CommitUpload;
using CommandAbortUpload = Dfs.Shared.Commands.AbortUpload;

namespace Dfs.Tests.Metadata;

public sealed class WorkspaceQuotaSharingTests : IAsyncDisposable
{
    [Fact]
    public async Task Organization_creator_cannot_revoke_root_grant_or_remove_self()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        var user = await admin.CreateUserAsync("orgowner", "Password123!");
        var owner = await LoginAsync(host, "orgowner", "Password123!");
        var org = await owner.CreateOrganizationAsync("First", "first");
        var rootGrant = (await owner.ListGrantsAsync(org.RootPath))
            .Single(g => g.Id == $"g-org-admin-{org.Id}-{user.Id}");
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => owner.RevokeGrantAsync(rootGrant.Id))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => owner.SetOrganizationMemberAsync(org.Id, user.Id, false))).Code);
    }

    [Fact]
    public async Task File_grant_allows_navigation_to_only_shared_organization_resource()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        await admin.CreateUserAsync("orgowner", "Password123!");
        var member = await admin.CreateUserAsync("orgmember", "Password123!");
        var owner = await LoginAsync(host, "orgowner", "Password123!");
        var org = await owner.CreateOrganizationAsync("First", "first");
        await owner.SetOrganizationMemberAsync(org.Id, member.Id, true);
        await owner.CreateFolderAsync(org.RootPath + "/docs");
        await owner.CreateFolderAsync(org.RootPath + "/private");
        var session = (await owner.LoginAsync("orgowner", "Password123!")).Session;
        await MetadataCommitFileAsync(host, session, org.RootPath + "/docs/report.txt", 1024);
        await owner.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, member.Id, org.RootPath + "/docs/report.txt");
        var client = await LoginAsync(host, "orgmember", "Password123!");
        Assert.Equal("docs", Assert.Single(await client.ListDirAsync(org.RootPath)).Name);
        Assert.Equal("report.txt", Assert.Single(await client.ListDirAsync(org.RootPath + "/docs")).Name);
        Assert.NotEmpty(await client.ListVersionsAsync(org.RootPath + "/docs/report.txt"));
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => client.ListDirAsync(org.RootPath + "/private"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => client.CreateFolderAsync(org.RootPath + "/docs/no"))).Code);
    }

    [Fact]
    public async Task Organization_groups_retain_their_organization_id()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        var user = await admin.CreateUserAsync("orgowner", "Password123!");
        var owner = await LoginAsync(host, "orgowner", "Password123!");
        var first = await owner.CreateOrganizationAsync("First", "first");
        var second = await owner.CreateOrganizationAsync("Second", "second");
        var group = await owner.CreateOrganizationGroupAsync("Backend", first.Id);
        var secondGroup = await owner.CreateOrganizationGroupAsync("Backend", second.Id);
        Assert.NotEqual(group.Id, secondGroup.Id);
        var duplicate = await Assert.ThrowsAsync<DfsException>(() => owner.CreateOrganizationGroupAsync("Backend", first.Id));
        Assert.Equal(ErrorCode.AlreadyExists, duplicate.Code);
        var groups = await owner.ListGroupsAsync();
        Assert.Equal(first.Id, groups.Single(g => g.Id == group.Id).OrganizationId);
        Assert.DoesNotContain(groups, g => g.Id == group.Id && g.OrganizationId == second.Id);
        var member = await admin.CreateUserAsync("orgmember", "Password123!");
        await owner.SetOrganizationMemberAsync(first.Id, member.Id, true);
        var memberClient = await LoginAsync(host, "orgmember", "Password123!");
        var visibleGroups = await memberClient.ListGroupsAsync();
        Assert.Contains(visibleGroups, g => g.Id == group.Id);
        Assert.DoesNotContain(visibleGroups, g => g.Id == secondGroup.Id);
    }

    private const long FiveGib = 5L * 1024 * 1024 * 1024;
    private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "dfs-ws-quota-" + Guid.NewGuid().ToString("N"));
    private readonly List<DfsClient> _clients = [];
    private MetadataServerHost? _host;

    private async Task<MetadataServerHost> StartHostAsync(int keepVersions = 5)
    {
        Directory.CreateDirectory(_tempDir);
        var config = new MetadataServerConfig(
            "metadata",
            "meta-ws",
            0,
            "127.0.0.1",
            ["127.0.0.1:0"],
            _tempDir,
            "workspace-quota-test-token-key-32b!",
            AdminUser: "admin",
            AdminPassword: "AdminPassword123!",
            KeepVersions: keepVersions,
            ReplicationFactor: 1,
            AllowSameHostReplicas: true);

        var host = new MetadataServerHost(config);
        await host.StartAsync();
        await host.Store.SubmitAsync(new RegisterDataServer("ds-1", "127.0.0.1:7001", 20L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024, DateTime.UtcNow));
        _host = host;
        return host;
    }

    private async Task<DfsClient> LoginAsync(MetadataServerHost host, string username, string password)
    {
        var client = new DfsClient(new DfsClientOptions { MetadataEndpoints = [$"127.0.0.1:{host.BoundPort}"] });
        _clients.Add(client);
        await client.LoginAsync(username, password);
        return client;
    }

    private static async Task<CommitUploadResponse> MetadataCommitFileAsync(
        MetadataServerHost host,
        string session,
        string path,
        long size,
        int baseVersion = 0)
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
        var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));

        await FrameCodec.WriteMessageAsync(stream, MessageType.CreateUpload, new CreateUpload(Guid.NewGuid().ToString("D"), session, path, size, baseVersion));
        var createFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(createFrame);
        if (createFrame!.Type == MessageType.Error)
        {
            var err = FrameSerialization.DeserializeJson<ErrorResponse>(createFrame.Payload);
            throw new DfsException(err.Code, err.Message, err.Details);
        }

        var createRes = FrameSerialization.DeserializeJson<CreateUploadResponse>(createFrame.Payload);
        var sha = new string('a', 64);
        var checksums = new ValueList<ChecksumInfo>();
        long remaining = size;
        foreach (var ch in createRes.Chunks)
        {
            var chunkLen = Math.Min(createRes.ChunkSize, remaining);
            remaining -= chunkLen;
            checksums.Add(new ChecksumInfo(ch.ChunkId, chunkLen, sha));
        }

        await FrameCodec.WriteMessageAsync(stream, MessageType.CommitUpload,
            new Dfs.Shared.Messages.CommitUpload(Guid.NewGuid().ToString("D"), session, createRes.UploadId, checksums));
        var commitFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(commitFrame);
        if (commitFrame!.Type == MessageType.Error)
        {
            var err = FrameSerialization.DeserializeJson<ErrorResponse>(commitFrame.Payload);
            throw new DfsException(err.Code, err.Message, err.Details);
        }

        return FrameSerialization.DeserializeJson<CommitUploadResponse>(commitFrame.Payload);
    }

    private static async Task<(string Session, RawFrame CreateResponseFrame)> RawCreateUploadAsync(
        MetadataServerHost host,
        string username,
        string password,
        string path,
        long size,
        int baseVersion = 0)
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
        var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));

        await FrameCodec.WriteMessageAsync(stream, MessageType.Login, new Login(Guid.NewGuid().ToString("D"), username, password));
        var loginRes = await FrameCodec.ReadMessageAsync<LoginResponse>(stream, MessageType.LoginResponse);
        Assert.NotNull(loginRes);

        await FrameCodec.WriteMessageAsync(stream, MessageType.CreateUpload, new CreateUpload(Guid.NewGuid().ToString("D"), loginRes!.Session, path, size, baseVersion));
        var createFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(createFrame);
        return (loginRes.Session, createFrame!);
    }

    [Fact]
    public async Task CreateUser_ProvisionsIsolatedWorkspace_AndBlocksCrossPrefixAndRootMutations()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");

        var userA = await admin.CreateUserAsync("user_a", "PassA123!");
        var userA2 = await admin.CreateUserAsync("user_a_2", "PassA2123!");
        var userB = await admin.CreateUserAsync("user_b", "PassB123!");

        var clientA = await LoginAsync(host, "user_a", "PassA123!");
        var clientA2 = await LoginAsync(host, "user_a_2", "PassA2123!");
        var clientB = await LoginAsync(host, "user_b", "PassB123!");

        var wsA = await clientA.GetWorkspaceInfoAsync();
        Assert.Equal("/home/user_a", wsA.HomePath);
        Assert.Equal(FiveGib, wsA.QuotaLimitBytes);
        Assert.Equal(0, wsA.UsedBytes);
        Assert.False(wsA.IsAdmin);

        var adminWs = await admin.GetWorkspaceInfoAsync();
        Assert.Equal("/", adminWs.HomePath);
        Assert.True(adminWs.IsAdmin);

        // user_a can create & list inside /home/user_a
        await clientA.CreateFolderAsync("/home/user_a/docs");
        Assert.Single(await clientA.ListDirAsync("/home/user_a"));

        // user_a is blocked from "/", "/home", "/home/user_b", and prefix-collision "/home/user_a_2"
        foreach (var forbiddenPath in new[] { "/", "/home", "/home/user_b", "/home/user_a_2" })
        {
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.ListDirAsync(forbiddenPath))).Code);
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.StatAsync(forbiddenPath))).Code);
        }

        // Prefix collision protection: user_a_2 cannot read/write /home/user_a and vice versa
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA2.ListDirAsync("/home/user_a/docs"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.CreateFolderAsync("/home/user_a/hijack"))).Code);

        // Path traversal is rejected as BadRequest by NamespacePath
        Assert.Equal(ErrorCode.BadRequest, (await Assert.ThrowsAsync<DfsException>(() => clientA.ListDirAsync("/home/user_a/../user_b"))).Code);

        // user_a cannot delete, rename, or move their own workspace root /home/user_a
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.DeleteItemAsync("/home/user_a"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.RenameAsync("/home/user_a", "hacked"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.MoveAsync("/home/user_a", "/home/user_b"))).Code);
    }

    [Fact]
    public async Task AntiEnumeration_MissingPathsOutsideAuthorizedScope_ReturnForbiddenNotFound()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        await admin.CreateUserAsync("user_a", "PassA123!");
        await admin.CreateUserAsync("user_b", "PassB123!");
        await admin.CreateFolderAsync("/admin_secret");

        var clientA = await LoginAsync(host, "user_a", "PassA123!");

        // Missing paths under "/", "/home", "/home/user_b", "/admin_secret" must return Forbidden, NOT NotFound
        foreach (var hiddenMissing in new[]
        {
            "/nonexistent-top",
            "/home/nonexistent_user",
            "/home/nonexistent_user/secret.txt",
            "/home/user_b/does-not-exist",
            "/admin_secret/missing.txt"
        })
        {
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.StatAsync(hiddenMissing))).Code);
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.ListDirAsync(hiddenMissing))).Code);
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.CreateFolderAsync(hiddenMissing))).Code);
            Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.DeleteItemAsync(hiddenMissing))).Code);
        }

        // Missing file under user_a's OWN authorized workspace legitimately returns NotFound
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<DfsException>(() => clientA.StatAsync("/home/user_a/missing-inside.txt"))).Code);

        // Unauthorized ReplicationStatus on unknown FileId returns Forbidden for non-admin
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientA.GetReplicationStatusAsync("i-unknown-id"))).Code);
    }

    [Fact]
    public async Task Quota5Gb_EnforcesPendingConcurrentUploads_PruneDelta_AndDeleteRefund()
    {
        var host = await StartHostAsync(keepVersions: 2);
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        await admin.CreateUserAsync("user_a", "PassA123!");
        var clientA = await LoginAsync(host, "user_a", "PassA123!");

        // 1. Over-limit single CreateUpload (> 5 GiB? wait: maxFileSize per file is 2 GiB, so fill 2+2+1 and test parallel 1.5GB)
        // First open concurrent in-flight uploads: 2 GiB + 2 GiB + 0.5 GiB = 4.5 GiB pending
        var (sessA, f1) = await RawCreateUploadAsync(host, "user_a", "PassA123!", "/home/user_a/part1.bin", 2L * 1024 * 1024 * 1024);
        Assert.Equal(MessageType.CreateUploadResponse, f1.Type);
        var up1 = FrameSerialization.DeserializeJson<CreateUploadResponse>(f1.Payload);

        var (_, f2) = await RawCreateUploadAsync(host, "user_a", "PassA123!", "/home/user_a/part2.bin", 2L * 1024 * 1024 * 1024);
        Assert.Equal(MessageType.CreateUploadResponse, f2.Type);
        var up2 = FrameSerialization.DeserializeJson<CreateUploadResponse>(f2.Payload);

        var (_, f3) = await RawCreateUploadAsync(host, "user_a", "PassA123!", "/home/user_a/part3.bin", 600L * 1024 * 1024);
        Assert.Equal(MessageType.CreateUploadResponse, f3.Type);
        var up3 = FrameSerialization.DeserializeJson<CreateUploadResponse>(f3.Payload);

        var wsPending = await clientA.GetWorkspaceInfoAsync();
        Assert.Equal((4L * 1024 + 600) * 1024 * 1024, wsPending.PendingBytes);

        // Concurrent 4th upload of 600 MiB pushes total pending over 5 GiB -> rejected with QuotaExceeded!
        var (_, f4Denied) = await RawCreateUploadAsync(host, "user_a", "PassA123!", "/home/user_a/part4.bin", 600L * 1024 * 1024);
        Assert.Equal(MessageType.Error, f4Denied.Type);
        var err4 = FrameSerialization.DeserializeJson<ErrorResponse>(f4Denied.Payload);
        Assert.Equal(ErrorCode.QuotaExceeded, err4.Code);

        // Abort up3 (600 MiB) frees pending quota so a 600 MiB upload now succeeds
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
            var stream = tcp.GetStream();
            await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));
            await FrameCodec.WriteMessageAsync(stream, MessageType.AbortUpload, new Dfs.Shared.Messages.AbortUpload(Guid.NewGuid().ToString("D"), sessA, up3.UploadId));
            await FrameCodec.ReadMessageAsync<AbortUploadResponse>(stream, MessageType.AbortUploadResponse);
            await FrameCodec.WriteMessageAsync(stream, MessageType.AbortUpload, new Dfs.Shared.Messages.AbortUpload(Guid.NewGuid().ToString("D"), sessA, up2.UploadId));
            await FrameCodec.ReadMessageAsync<AbortUploadResponse>(stream, MessageType.AbortUploadResponse);
            await FrameCodec.WriteMessageAsync(stream, MessageType.AbortUpload, new Dfs.Shared.Messages.AbortUpload(Guid.NewGuid().ToString("D"), sessA, up1.UploadId));
            await FrameCodec.ReadMessageAsync<AbortUploadResponse>(stream, MessageType.AbortUploadResponse);
        }

        Assert.Equal(0, (await clientA.GetWorkspaceInfoAsync()).PendingBytes);

        // 2. Test CommitUpload + KEEP_VERSIONS=2 prune delta + DeleteItem refund
        // Upload v1 (1000 bytes), v2 (2000 bytes) -> used = 3000 bytes
        await MetadataCommitFileAsync(host, sessA, "/home/user_a/versioned.bin", 1000, baseVersion: 0);
        await MetadataCommitFileAsync(host, sessA, "/home/user_a/versioned.bin", 2000, baseVersion: 1);
        Assert.Equal(3000, (await clientA.GetWorkspaceInfoAsync()).UsedBytes);

        // Upload v3 (500 bytes) -> prunes v1 (1000 bytes), retains v2 (2000) + v3 (500) -> used = 2500 bytes!
        await MetadataCommitFileAsync(host, sessA, "/home/user_a/versioned.bin", 500, baseVersion: 2);
        Assert.Equal(2500, (await clientA.GetWorkspaceInfoAsync()).UsedBytes);

        // Delete file -> refunds all retained version sizes -> used = 0 bytes!
        await clientA.DeleteItemAsync("/home/user_a/versioned.bin");
        Assert.Equal(0, (await clientA.GetWorkspaceInfoAsync()).UsedBytes);
    }

    [Fact]
    public async Task FolderSharing_NearestAncestorLookup_ProtectsSharedRoot_AndChargesOwnerQuota()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        var userA = await admin.CreateUserAsync("user_a", "PassA123!");
        var userB = await admin.CreateUserAsync("user_b", "PassB123!");

        var clientA = await LoginAsync(host, "user_a", "PassA123!");
        var clientB = await LoginAsync(host, "user_b", "PassB123!");

        // user_a creates private and shared folders, and shares /home/user_a/du-an-x as Editor to user_b
        await clientA.CreateFolderAsync("/home/user_a/rieng-tu");
        await clientA.CreateFolderAsync("/home/user_a/du-an-x");
        await clientA.CreateFolderAsync("/home/user_a/du-an-x/chi-doc");

        var targetsA = await clientA.ListShareTargetsAsync();
        Assert.Contains(targetsA.Users, u => u.Id == userB.Id && u.Username == "user_b");

        await clientA.CreateGrantAsync(BuiltInRoles.EditorId, SubjectType.User, userB.Id, "/home/user_a/du-an-x");
        // Narrow permission inside child folder using Nearest-Ancestor Lookup
        await clientA.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, userB.Id, "/home/user_a/du-an-x/chi-doc");

        // user_b sees du-an-x in SharedWithMe, without needing permission on /home or /home/user_a
        var sharedB = await clientB.ListSharedWithMeAsync();
        Assert.Contains(sharedB, s => s.Item.Path == "/home/user_a/du-an-x" && s.OwnerUsername == "user_a" && s.RoleId == BuiltInRoles.EditorId);

        // Traverse works for du-an-x, private remains Forbidden
        var insideShared = await clientB.ListDirAsync("/home/user_a/du-an-x");
        Assert.Single(insideShared);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.ListDirAsync("/home/user_a/rieng-tu"))).Code);

        // user_b is blocked from deleting, renaming, or moving the shared folder root /home/user_a/du-an-x
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.DeleteItemAsync("/home/user_a/du-an-x"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.RenameAsync("/home/user_a/du-an-x", "hacked"))).Code);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.MoveAsync("/home/user_a/du-an-x", "/home/user_b"))).Code);

        // Nearest-Ancestor: user_b can list/read inside chi-doc, but CANNOT create/write inside chi-doc
        await clientB.ListDirAsync("/home/user_a/du-an-x/chi-doc");
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.CreateFolderAsync("/home/user_a/du-an-x/chi-doc/denied"))).Code);

        // user_b uploads file inside du-an-x -> succeeds, charges quota to user_a (NOT user_b), and Audit records user_b
        var (sessB, fShared) = await RawCreateUploadAsync(host, "user_b", "PassB123!", "/home/user_a/du-an-x/notes.txt", 4096);
        Assert.Equal(MessageType.CreateUploadResponse, fShared.Type);
        await MetadataCommitFileAsync(host, sessB, "/home/user_a/du-an-x/notes.txt", 4096, baseVersion: 0);

        Assert.Equal(4096, (await clientA.GetWorkspaceInfoAsync()).UsedBytes);
        Assert.Equal(0, (await clientB.GetWorkspaceInfoAsync()).UsedBytes);

        // user_b cannot move file from user_a's shared folder into user_b's own workspace
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<DfsException>(() => clientB.MoveAsync("/home/user_a/du-an-x/notes.txt", "/home/user_b"))).Code);

        // user_b CAN delete/rename child item inside du-an-x
        await clientB.RenameAsync("/home/user_a/du-an-x/notes.txt", "notes-v2.txt");
        await clientB.DeleteItemAsync("/home/user_a/du-an-x/notes-v2.txt");
        Assert.Equal(0, (await clientA.GetWorkspaceInfoAsync()).UsedBytes);

        // Audit log recorded user_b as actor on CreateUpload & CommitUpload
        var audit = await host.Store.ListAuditAsync(null, null, userB.Id, 50);
        Assert.Contains(audit, a => a.UserId == userB.Id && a.Action == nameof(MessageType.CommitUpload) && a.Allowed);
    }

    [Fact]
    public async Task RaftCommandCodec_AndOpLogReplay_PreserveWorkspacesAndQuotaDeterministically()
    {
        var storeDir = Path.Combine(_tempDir, "determinism");
        Directory.CreateDirectory(storeDir);
        var logPath = Path.Combine(storeDir, "oplog.jsonl");
        var dbPath = Path.Combine(storeDir, "metadata.db");
        var replayDbPath = Path.Combine(storeDir, "replay.db");

        var sha = new string('b', 64);
        using (var store = new MetadataStore(logPath, dbPath, Path.Combine(storeDir, "snap"), snapshotIntervalOps: 2))
        {
            await new Dfs.MetadataServer.Security.BuiltInRoleSeeder(store).SeedAsync();
            var createCmd = new CreateUserCommand("u-det", "detuser", "hash", "salt", T0);
            Assert.True((await store.SubmitAsync(createCmd)).Success);

            var ws = await store.FindWorkspaceByUserIdAsync("u-det");
            Assert.NotNull(ws);
            Assert.Equal("/home/detuser", ws!.HomePath);

            var begin = new CommandBeginUpload(
                "up-det-1", "i-det-1", ws.RootItemId, "f.bin", "u-det", 2048, 0, 4096,
                new ValueList<PlannedChunk>([new PlannedChunk(0, "c-det-1", new ValueList<string>(["127.0.0.1:7001"]))]),
                T0.AddSeconds(1));
            var commit = new CommandCommitUpload(
                "up-det-1",
                new ValueList<ChecksumInfo>([new ChecksumInfo("c-det-1", 2048, sha)]),
                KeepVersions: 2,
                T0.AddSeconds(2));

            // Verify Raft CommandCodec round-trip preserves exact bytes/semantics
            Assert.Equal(createCmd, CommandCodec.Deserialize(CommandCodec.Serialize(createCmd)));
            Assert.Equal(begin, CommandCodec.Deserialize(CommandCodec.Serialize(begin)));
            Assert.Equal(commit, CommandCodec.Deserialize(CommandCodec.Serialize(commit)));

            Assert.True((await store.SubmitAsync(begin)).Success);
            Assert.True((await store.SubmitAsync(commit)).Success);
            Assert.Equal(2048, (await store.FindWorkspaceByUserIdAsync("u-det"))!.UsedBytes);
        }

        // Replay OpLog into a brand new SQLite DB (simulating Raft/Snapshot state rebuild)
        using var replayed = new MetadataStore(logPath, replayDbPath);
        var replayedWs = await replayed.FindWorkspaceByUserIdAsync("u-det");
        Assert.NotNull(replayedWs);
        Assert.Equal("/home/detuser", replayedWs!.HomePath);
        Assert.Equal(2048, replayedWs.UsedBytes);
        Assert.NotNull(await replayed.FindItemByPathAsync("/home/detuser/f.bin"));
    }

    [Fact]
    public async Task DesktopViewModels_IsolateWorkspace_DisplayQuota_AndSupportSharedWithMeAndShare()
    {
        var host = await StartHostAsync();
        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        await admin.CreateUserAsync("alice", "AlicePass1!");
        var bob = await admin.CreateUserAsync("bob", "BobPass1!");

        var aliceClient = await LoginAsync(host, "alice", "AlicePass1!");
        var bobClient = await LoginAsync(host, "bob", "BobPass1!");

        await aliceClient.CreateFolderAsync("/home/alice/team-folder");
        await aliceClient.CreateGrantAsync(BuiltInRoles.ViewerId, SubjectType.User, bob.Id, "/home/alice/team-folder");

        var shell = new UserShellViewModel(bobClient, new UserRef(bob.Id, "bob"), () => { });
        await shell.InitializationTask;

        Assert.Equal("/home/bob", shell.FileBrowserVm.WorkspaceRootPath);
        Assert.Equal("/home/bob", shell.FileBrowserVm.CurrentPath);
        Assert.False(shell.FileBrowserVm.CanNavigateUp);
        Assert.True(shell.HasQuota);

        // Switch to Shared with me view
        await shell.FileBrowserVm.EnterSharedModeAsync();
        Assert.True(shell.FileBrowserVm.IsSharedMode);
        Assert.Contains(shell.FileBrowserVm.Items, i => i.Path == "/home/alice/team-folder");
        Assert.False(shell.FileBrowserVm.IsLoading);

        // Regression test: switching to Shared with me while a directory load is still in-flight must not drop the navigation
        var reloadTask = shell.FileBrowserVm.EnterWorkspaceModeAsync();
        await shell.FileBrowserVm.EnterSharedModeAsync();
        await reloadTask;
        Assert.True(shell.FileBrowserVm.IsSharedMode);
        Assert.Contains(shell.FileBrowserVm.Items, i => i.Path == "/home/alice/team-folder");
        Assert.False(shell.FileBrowserVm.IsLoading);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _clients)
        {
            c.Dispose();
        }
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
