using System.Net.Sockets;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Handlers;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;

namespace Dfs.Tests.MetadataServer;

public sealed class MetadataHaHardeningTests : IDisposable
{
    private const string TokenKey = "test-ha-hardening-token-key-32-bytes!!";
    private readonly string _tempDir;

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    public MetadataHaHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dfs-ha-meta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private MetadataServerConfig CreateConfig(int rf = 3) => new(
        NodeRole: "metadata",
        NodeId: "meta-ha-test",
        ListenPort: 0,
        AdvertiseHost: "127.0.0.1",
        MetadataEndpoints: ["127.0.0.1:0"],
        DataDir: _tempDir,
        TokenKey: TokenKey,
        AdminUser: "admin",
        AdminPassword: "AdminPassword123!",
        ReplicationFactor: rf,
        AllowSameHostReplicas: true);

    private static async Task<string> SeedCommittedFileAsync(
        MetadataStore store,
        string name,
        IReadOnlyList<(string ChunkId, int Size, string[] ServerIds)> chunks,
        DateTime now)
    {
        var itemId = $"item-{Guid.NewGuid():N}";
        var uploadId = $"up-{Guid.NewGuid():N}";
        var totalSize = chunks.Sum(c => (long)c.Size);
        var planned = chunks.Select((c, idx) => new PlannedChunk(
            idx, c.ChunkId, new ValueList<string>(c.ServerIds))).ToList();
        var beginRes = await store.SubmitAsync(
            new Dfs.Shared.Commands.BeginUpload(uploadId, itemId, "root", name, "u-admin", totalSize, 0, 4 * 1024 * 1024, new ValueList<PlannedChunk>(planned), now));
        Assert.True(beginRes.Success, beginRes.Message);

        var checksums = chunks.Select(c => new ChecksumInfo(c.ChunkId, c.Size, new string('a', 64))).ToList();
        var commitRes = await store.SubmitAsync(
            new Dfs.Shared.Commands.CommitUpload(uploadId, new ValueList<ChecksumInfo>(checksums), 5, now));
        Assert.True(commitRes.Success, commitRes.Message);

        var item = await store.FindItemByIdAsync(itemId);
        Assert.NotNull(item);
        return item!.Id;
    }

    [Fact]
    public async Task Ha03_ChunkReportMissingPreviouslyAssignedChunks_RemovesStaleLocationAndSignalsRepair()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        await using var host = new MetadataServerHost(CreateConfig(rf: 3), timeProvider: clock);
        await host.StartAsync();

        var store = (MetadataStore)host.Store;
        var now = clock.GetUtcNow().UtcDateTime;
        await store.SubmitAsync(new RegisterDataServer("ds-1", "127.0.0.1:7101", 1_000_000, 900_000, now));
        await store.SubmitAsync(new RegisterDataServer("ds-2", "127.0.0.1:7102", 1_000_000, 900_000, now));
        await store.SubmitAsync(new RegisterDataServer("ds-3", "127.0.0.1:7103", 1_000_000, 900_000, now));

        var fileId = await SeedCommittedFileAsync(store, "wiped.bin",
            [("c-wiped-1", 128, ["ds-1", "ds-2", "ds-3"])], now);

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = client.GetStream();
        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Data);
        await HandshakeHandler.ClientHandshakeAsync(stream, hello);

        var signer = new DataTokenSigner(TokenKey, clock);
        var nodeToken = signer.SignNode("ds-1");
        var report = new ChunkReport(Guid.NewGuid().ToString("D"), "ds-1", new ValueList<ChunkInfo>([]), nodeToken);
        await FrameCodec.WriteMessageAsync(stream, MessageType.ChunkReport, report);
        var response = await FrameCodec.ReadMessageAsync<ChunkReportResponse>(stream, MessageType.ChunkReportResponse);

        Assert.NotNull(response);
        Assert.Equal(report.RequestId, response.RequestId);

        var locations = await store.GetVersionChunksAsync(fileId, 1);
        var loc = Assert.Single(locations);
        Assert.DoesNotContain("127.0.0.1:7101", loc.Servers);
        Assert.Equal(["127.0.0.1:7102", "127.0.0.1:7103"], loc.Servers.OrderBy(x => x).ToArray());

        var underReplicated = store.GetUnderReplicatedChunks(3);
        Assert.Contains(underReplicated, c => c.ChunkId == "c-wiped-1" && c.AliveServerIds.Count == 2);
    }

    [Fact]
    public async Task Ha04_ReportBadReplicaChecksumMismatch_RemovesBadReplicaQueuesGcAndTriggersRepair()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        using var store = new MetadataStore(Path.Combine(_tempDir, "ha04.oplog"), Path.Combine(_tempDir, "ha04.db"));
        var now = clock.GetUtcNow().UtcDateTime;
        await store.SubmitAsync(new RegisterDataServer("ds-1", "127.0.0.1:7201", 1_000_000, 900_000, now));
        await store.SubmitAsync(new RegisterDataServer("ds-2", "127.0.0.1:7202", 1_000_000, 900_000, now));

        var fileId = await SeedCommittedFileAsync(store, "corrupt.bin",
            [("c-bad-1", 256, ["ds-1", "ds-2"])], now);

        var signer = new DataTokenSigner(TokenKey, clock);
        var gc = new ChunkGarbageCollector(() => true, isChunkLive: store.IsChunkLive, isReplicaLive: store.IsReplicaLive);
        var repairSignaled = false;
        var handler = new TransferHandler(
            store, signer, timeProvider: clock, garbageCollector: gc,
            replicationFactor: 2, allowSameHostReplicas: true,
            onRepairNeeded: () => repairSignaled = true);

        await store.SubmitAsync(new Dfs.Shared.Commands.CreateUser("u-admin", "admin", "hash", "salt", now));
        var sessRes = await store.SubmitAsync(new CreateSession("sess-1", "u-admin", now.AddHours(1), now));
        Assert.True(sessRes.Success, sessRes.Message);
        await handler.ReportBadReplicaAsync(new ReportBadReplica("req-1", "sess-1", fileId, 1, "c-bad-1", "127.0.0.1:7201", "ChecksumMismatch"));

        Assert.True(repairSignaled);
        var chunks = await store.GetVersionChunksAsync(fileId, 1);
        Assert.Equal(["127.0.0.1:7202"], chunks[0].Servers.ToArray());
        Assert.False(store.IsReplicaLive("127.0.0.1:7201", "c-bad-1"));
        Assert.True(store.IsReplicaLive("127.0.0.1:7202", "c-bad-1"));
        Assert.Equal(1, gc.PendingCount);

        // Reporting the LAST surviving replica must NOT remove it!
        repairSignaled = false;
        await handler.ReportBadReplicaAsync(new ReportBadReplica("req-2", "sess-1", fileId, 1, "c-bad-1", "127.0.0.1:7202", "ChecksumMismatch"));
        Assert.False(repairSignaled);
        var chunksAfter = await store.GetVersionChunksAsync(fileId, 1);
        Assert.Equal(["127.0.0.1:7202"], chunksAfter[0].Servers.ToArray());
    }

    [Fact]
    public void Ha08_CalculateUsableClusterBytes_HeterogeneousAndHomogeneousFormulas()
    {
        const long GB = 1_000_000_000L;
        var now = DateTime.UtcNow;
        var hetero = new[]
        {
            new DataServerInfo("n1", "10.0.0.1:7001", DataServerStatus.Alive, 500 * GB, 500 * GB, 0, now),
            new DataServerInfo("n2", "10.0.0.2:7001", DataServerStatus.Alive, 200 * GB, 200 * GB, 0, now),
            new DataServerInfo("n3", "10.0.0.3:7001", DataServerStatus.Alive, 100 * GB, 100 * GB, 0, now),
            new DataServerInfo("n4", "10.0.0.4:7001", DataServerStatus.Alive, 50 * GB, 50 * GB, 0, now),
            new DataServerInfo("n5", "10.0.0.5:7001", DataServerStatus.Alive, 50 * GB, 50 * GB, 0, now),
        };

        Assert.Equal(200 * GB, ChunkPlacement.CalculateUsableClusterBytes(hetero, replicationFactor: 3, faultToleranceNodes: 0));
        Assert.Equal(100 * GB, ChunkPlacement.CalculateUsableClusterBytes(hetero, replicationFactor: 3, faultToleranceNodes: 1));

        var homo = Enumerable.Range(1, 5)
            .Select(i => new DataServerInfo($"h{i}", $"10.0.1.{i}:7001", DataServerStatus.Alive, 72 * GB, 72 * GB, 0, now))
            .ToArray();

        Assert.Equal(96 * GB, ChunkPlacement.CalculateUsableClusterBytes(homo, replicationFactor: 3, faultToleranceNodes: 1));
        Assert.Equal(72 * GB, ChunkPlacement.CalculateUsableClusterBytes(homo, replicationFactor: 3, faultToleranceNodes: 2));
    }

    [Fact]
    public async Task Ha08_ProportionalPlacement_AndInFlightUploadOvercommitPrevention()
    {
        var now = DateTime.UtcNow;
        var servers = new[]
        {
            new DataServerInfo("n1", "10.0.0.1:7001", DataServerStatus.Alive, 500_000, 250_000, 0, now),
            new DataServerInfo("n2", "10.0.0.2:7001", DataServerStatus.Alive, 100_000, 90_000, 0, now),
            new DataServerInfo("n3", "10.0.0.3:7001", DataServerStatus.Alive, 100_000, 80_000, 0, now),
        };
        var freeMap = servers.ToDictionary(s => s.Address, s => s.FreeBytes, StringComparer.OrdinalIgnoreCase);

        var selected = ChunkPlacement.SelectReplicas(servers, freeMap, requiredBytes: 10_000, replicationFactor: 2, allowSameHostReplicas: false);
        Assert.Equal(["10.0.0.2:7001", "10.0.0.3:7001"], selected);

        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var ha08Dir = Path.Combine(_tempDir, "ha08-host");
        Directory.CreateDirectory(ha08Dir);
        var cfg = new MetadataServerConfig(
            NodeRole: "metadata", NodeId: "meta-ha08", ListenPort: 0,
            AdvertiseHost: "127.0.0.1", MetadataEndpoints: ["127.0.0.1:0"],
            DataDir: ha08Dir, TokenKey: TokenKey,
            AdminUser: "admin", AdminPassword: "AdminPassword123!",
            ReplicationFactor: 2, AllowSameHostReplicas: false);
        await using var host = new MetadataServerHost(cfg, timeProvider: clock);
        await host.StartAsync();

        var t = clock.GetUtcNow().UtcDateTime;
        await host.Store.SubmitAsync(new RegisterDataServer("ds-1", "10.0.0.1:7001", 10_000, 6_000, t));
        await host.Store.SubmitAsync(new RegisterDataServer("ds-2", "10.0.0.2:7001", 10_000, 6_000, t));

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = client.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));

        await FrameCodec.WriteMessageAsync(stream, MessageType.Login, new Login(Guid.NewGuid().ToString("D"), "admin", "AdminPassword123!"));
        var loginResp = await FrameCodec.ReadMessageAsync<LoginResponse>(stream, MessageType.LoginResponse);

        await FrameCodec.WriteMessageAsync(stream, MessageType.CreateUpload, new CreateUpload("req-u1", loginResp.Session, "/first.bin", 5_000, 0));
        var up1 = await FrameCodec.ReadMessageAsync<CreateUploadResponse>(stream, MessageType.CreateUploadResponse);
        Assert.Single(up1.Chunks);

        await FrameCodec.WriteMessageAsync(stream, MessageType.CreateUpload, new CreateUpload("req-u2", loginResp.Session, "/second.bin", 5_000, 0));
        var errFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(errFrame);
        Assert.Equal(MessageType.ErrorResponse, errFrame!.Type);
        var err = FrameSerialization.DeserializeJson<ErrorResponse>(errFrame.Payload);
        Assert.Equal(ErrorCode.Unavailable, err.Code);
    }

    [Fact]
    public async Task Ha09_RepairManager_Uses30sTimeout_AndPlansTwoTargetsForSingleReplicaChunkInOnePass()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        using var store = new MetadataStore(Path.Combine(_tempDir, "ha09.oplog"), Path.Combine(_tempDir, "ha09.db"));
        var now = clock.GetUtcNow().UtcDateTime;
        await store.SubmitAsync(new RegisterDataServer("ds-1", "10.0.0.1:7001", 100_000, 90_000, now));
        await store.SubmitAsync(new RegisterDataServer("ds-2", "10.0.0.2:7001", 100_000, 90_000, now));
        await store.SubmitAsync(new RegisterDataServer("ds-3", "10.0.0.3:7001", 100_000, 90_000, now));

        await SeedCommittedFileAsync(store, "single-rep.bin",
            [("c-single-1", 1024, ["ds-1"])], now);

        var copiedTargets = new List<string>();
        var signer = new DataTokenSigner(TokenKey, clock);
        await using var manager = new RepairManager(
            store,
            signer,
            isLeader: () => true,
            getUnderReplicatedChunks: rf => store.GetUnderReplicatedChunks(rf),
            timeProvider: clock,
            replicationFactor: 3,
            allowSameHostReplicas: false,
            sendCopyChunk: (target, req, _) =>
            {
                lock (copiedTargets) copiedTargets.Add(target.NodeId);
                return Task.FromResult(new CopyChunkResponse(req.RequestId, req.ChunkId, 1024, req.ExpectedSha256));
            });

        Assert.Equal(TimeSpan.FromSeconds(30), manager.RequestTimeout);
        var repaired = await manager.RepairOnceAsync();
        Assert.Equal(2, repaired);
        Assert.Equal(["ds-2", "ds-3"], copiedTargets.OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task Ha10_GarbageCollector_RequeuesFailedDeletesWithBoundedRetries()
    {
        await using var gc = new ChunkGarbageCollector(
            isLeader: () => true,
            requestTimeout: TimeSpan.FromMilliseconds(200),
            maxRetries: 2);

        gc.Enqueue("127.0.0.1:1", "c-orphan-1");
        Assert.Equal(1, gc.PendingCount);

        await gc.FlushAsync();
        Assert.Equal(1, gc.PendingCount);

        await gc.FlushAsync();
        Assert.Equal(1, gc.PendingCount);

        await gc.FlushAsync();
        Assert.Equal(0, gc.PendingCount);
    }
}
