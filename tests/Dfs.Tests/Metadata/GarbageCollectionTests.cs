using System.Net.Sockets;
using System.Security.Cryptography;
using Dfs.Client.Core;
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
using AbortUploadRequest = Dfs.Shared.Messages.AbortUpload;
using CommandBeginUpload = Dfs.Shared.Commands.BeginUpload;
using CommandCommitUpload = Dfs.Shared.Commands.CommitUpload;
using CommandDeleteItem = Dfs.Shared.Commands.DeleteItem;
using MessageCreateFolder = Dfs.Shared.Messages.CreateFolder;

namespace Dfs.Tests.Metadata;

public sealed class GarbageCollectionTests : IAsyncDisposable
{
    private const string TokenKey = "gc-test-token-secret-1234567890";
    private readonly string _metaDir;
    private readonly string _dataDir;
    private readonly ChunkStorage _storage;
    private MetadataStore? _store;
    private MetadataServerHost? _metaHost;
    private DataServerHost? _dataHost;
    private HeartbeatClient? _heartbeatClient;
    private DfsClient? _client;

    public GarbageCollectionTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _metaDir = Path.Combine(Path.GetTempPath(), $"dfs-gc-meta-{id}");
        _dataDir = Path.Combine(Path.GetTempPath(), $"dfs-gc-data-{id}");
        _storage = new ChunkStorage(_dataDir, configuredCapacity: 10L * 1024 * 1024 * 1024);
    }

    private MetadataServerConfig CreateMetaConfig(int keepVersions = 5, int uploadTimeoutMinutes = 60) => new(
        NodeRole: "metadata",
        NodeId: "m-gc",
        ListenPort: 0,
        AdvertiseHost: "127.0.0.1",
        MetadataEndpoints: ["127.0.0.1:7000"],
        DataDir: _metaDir,
        TokenKey: TokenKey,
        AdminUser: "admin",
        AdminPassword: "admin-pass-123",
        KeepVersions: keepVersions,
        UploadTimeoutMinutes: uploadTimeoutMinutes);

    private async Task InitializeClusterAsync(int keepVersions = 5, int uploadTimeoutMinutes = 60, TimeProvider? timeProvider = null)
    {
        var metaConfig = CreateMetaConfig(keepVersions, uploadTimeoutMinutes);
        _store = new MetadataStore(metaConfig.OpLogPath, metaConfig.DatabasePath);
        _metaHost = new MetadataServerHost(metaConfig, _store, timeProvider: timeProvider);
        await _metaHost.StartAsync();

        var dataConfig = new DataServerConfig(
            NodeRole: "data",
            NodeId: "ds-gc-1",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: [$"127.0.0.1:{_metaHost.BoundPort}"],
            DataDir: _dataDir,
            TokenKey: TokenKey,
            CapacityBytes: 10L * 1024 * 1024 * 1024);

        _dataHost = new DataServerHost(dataConfig, _storage, timeProvider);
        await _dataHost.StartAsync();

        var registeredConfig = dataConfig with { ListenPort = _dataHost.BoundPort };
        _heartbeatClient = new HeartbeatClient(registeredConfig, _storage, reconnectDelay: TimeSpan.FromMilliseconds(50));
        await _heartbeatClient.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !_heartbeatClient.IsRegistered)
        {
            await Task.Delay(25);
        }
        Assert.True(_heartbeatClient.IsRegistered);

        _client = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{_metaHost.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(10)
        });
        await _client.LoginAsync(metaConfig.AdminUser, metaConfig.AdminPassword);
    }

    [Fact]
    public async Task ReturningDataServer_ChunkReport_RemovesExcessReplicaAndUpdatesMetadata()
    {
        var config = CreateMetaConfig() with { ReplicationFactor = 1 };
        _store = new MetadataStore(config.OpLogPath, config.DatabasePath);
        _metaHost = new MetadataServerHost(config, _store);
        await _metaHost.StartAsync();

        var oldConfig = new DataServerConfig("data", "ds-old", 0, "127.0.0.1",
            [$"127.0.0.1:{_metaHost.BoundPort}"], _dataDir, TokenKey, 1024 * 1024);
        _dataHost = new DataServerHost(oldConfig, _storage);
        await _dataHost.StartAsync();
        oldConfig = oldConfig with { ListenPort = _dataHost.BoundPort };

        var newDataDir = Path.Combine(_metaDir, "new-data");
        using var newStorage = new ChunkStorage(newDataDir, 1024 * 1024);
        var newConfig = oldConfig with { NodeId = "ds-new", ListenPort = 0, DataDir = newDataDir };
        await using var newHost = new DataServerHost(newConfig, newStorage);
        await newHost.StartAsync();

        var oldAddress = $"127.0.0.1:{_dataHost.BoundPort}";
        var newAddress = $"127.0.0.1:{newHost.BoundPort}";
        var payload = "replica bytes"u8.ToArray();
        var oldWrite = await _storage.WriteChunkAsync("c-returned", payload);
        await newStorage.WriteChunkAsync("c-returned", payload);
        var staleWrite = await _storage.WriteChunkAsync("c-stale-known", payload);
        await newStorage.WriteChunkAsync("c-stale-known", payload);

        Assert.True((await _store.SubmitAsync(new RegisterDataServer("ds-old", oldAddress, 1024 * 1024, 1024 * 1024, DateTime.UtcNow))).Success);
        Assert.True((await _store.SubmitAsync(new RegisterDataServer("ds-new", newAddress, 1024 * 1024, 1024 * 1024, DateTime.UtcNow))).Success);
        Assert.True((await _store.SubmitAsync(new CommandBeginUpload("up-returned", "item-returned", "root", "returned.bin", "admin",
            payload.Length, 0, 4096, new ValueList<PlannedChunk>([new PlannedChunk(0, "c-returned", [oldAddress, newAddress])]), DateTime.UtcNow))).Success);
        Assert.True((await _store.SubmitAsync(new CommandCommitUpload("up-returned",
            [new ChecksumInfo("c-returned", oldWrite.Size, oldWrite.Sha256)], 5, DateTime.UtcNow))).Success);
        Assert.True((await _store.SubmitAsync(new CommandBeginUpload("up-stale", "item-stale", "root", "stale.bin", "admin",
            payload.Length, 0, 4096, [new PlannedChunk(0, "c-stale-known", [newAddress])], DateTime.UtcNow))).Success);
        Assert.True((await _store.SubmitAsync(new CommandCommitUpload("up-stale",
            [new ChecksumInfo("c-stale-known", staleWrite.Size, staleWrite.Sha256)], 5, DateTime.UtcNow))).Success);

        _heartbeatClient = new HeartbeatClient(oldConfig, _storage, reconnectDelay: TimeSpan.FromMilliseconds(50));
        await _heartbeatClient.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await _storage.GetChunkCountAsync() != 0)
            await Task.Delay(25);

        Assert.True(_heartbeatClient.IsRegistered);
        Assert.Equal(0, await _storage.GetChunkCountAsync());
        Assert.Equal(2, await newStorage.GetChunkCountAsync());
        var chunk = Assert.Single(await _store.GetVersionChunksAsync("item-returned", 1));
        Assert.Equal([newAddress], chunk.Servers);
        Assert.Equal([newAddress], Assert.Single(await _store.GetVersionChunksAsync("item-stale", 1)).Servers);

        using var replayed = new MetadataStore(config.OpLogPath, Path.Combine(_metaDir, "replayed-excess.db"));
        Assert.Equal([newAddress], Assert.Single(await replayed.GetVersionChunksAsync("item-returned", 1)).Servers);
    }

    [Fact]
    public async Task ExcessReplicaRemoval_RequiresOtherHealthyReplicas()
    {
        var config = CreateMetaConfig();
        _store = new MetadataStore(config.OpLogPath, config.DatabasePath);
        var now = DateTime.UtcNow;
        await _store.SubmitAsync(new RegisterDataServer("ds-old", "127.0.0.1:7011", 1000, 1000, now));
        await _store.SubmitAsync(new RegisterDataServer("ds-new", "127.0.0.1:7012", 1000, 1000, now));
        await _store.SubmitAsync(new CommandBeginUpload("up-safe", "item-safe", "root", "safe.bin", "admin",
            4, 0, 4096, [new PlannedChunk(0, "c-safe", ["127.0.0.1:7011", "127.0.0.1:7012"])], now));
        await _store.SubmitAsync(new CommandCommitUpload("up-safe", [new ChecksumInfo("c-safe", 4, new string('a', 64))], 5, now));

        Assert.Empty(_store.GetExcessReplicaChunkIds("ds-old", ["c-safe"], 2));
        Assert.False((await _store.SubmitAsync(new RemoveExcessReplica("ds-old", "c-safe", 2, now))).Success);
        Assert.Equal(2, Assert.Single(await _store.GetVersionChunksAsync("item-safe", 1)).Servers.Count);
    }

    [Fact]
    public async Task Store_PrunedVersionsAndDeletedSubtree_RemoveOrphanedChunksAcrossReplay()
    {
        var config = CreateMetaConfig();
        _store = new MetadataStore(config.OpLogPath, config.DatabasePath);

        await _store.SubmitAsync(new RegisterDataServer("ds-1", "127.0.0.1:7001", 100000, 100000, DateTime.UtcNow));
        await _store.SubmitAsync(new Dfs.Shared.Commands.CreateFolder("f-sub", "root", "sub", "admin", DateTime.UtcNow));

        var sha = new string('a', 64);
        for (var v = 1; v <= 3; v++)
        {
            Assert.True((await _store.SubmitAsync(new CommandBeginUpload(
                $"up-{v}", "item-gc-1", "f-sub", "file.bin", "admin", 64, v - 1, 4096,
                new ValueList<PlannedChunk>([new PlannedChunk(0, $"c-v{v}", new ValueList<string>(["127.0.0.1:7001"]))]),
                DateTime.UtcNow))).Success);
            Assert.True((await _store.SubmitAsync(new CommandCommitUpload(
                $"up-{v}",
                new ValueList<ChecksumInfo>([new ChecksumInfo($"c-v{v}", 64, sha)]),
                KeepVersions: 1,
                DateTime.UtcNow))).Success);
        }

        // c-v1 and c-v2 were pruned and should be unknown; c-v3 must remain live
        Assert.Equal(["c-v1", "c-v2"], _store.GetUnknownChunkIds(["c-v1", "c-v2", "c-v3"]));
        Assert.True(_store.IsChunkLive("c-v3"));

        // Deleting folder subtree must also orphan c-v3
        Assert.True((await _store.SubmitAsync(new CommandDeleteItem("f-sub", DateTime.UtcNow))).Success);
        Assert.False(_store.IsChunkLive("c-v3"));
        Assert.Equal(["c-v1", "c-v2", "c-v3"], _store.GetUnknownChunkIds(["c-v1", "c-v2", "c-v3"]));

        // Replay oplog into a fresh SQLite DB and verify identical chunk state
        var replayedDb = Path.Combine(_metaDir, "replayed-gc.db");
        using var replayedStore = new MetadataStore(config.OpLogPath, replayedDb);
        Assert.False(replayedStore.IsChunkLive("c-v3"));
        Assert.Equal(["c-v1", "c-v2", "c-v3"], replayedStore.GetUnknownChunkIds(["c-v1", "c-v2", "c-v3"]));
    }

    [Fact]
    public async Task ChunkReport_AfterRestart_DeletesUnknownOrphanChunksAndPreservesLiveChunks()
    {
        var metaConfig = CreateMetaConfig();
        _store = new MetadataStore(metaConfig.OpLogPath, metaConfig.DatabasePath);
        _metaHost = new MetadataServerHost(metaConfig, _store);
        await _metaHost.StartAsync();

        var dataConfig = new DataServerConfig(
            NodeRole: "data",
            NodeId: "ds-restart-1",
            ListenPort: 7001,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: [$"127.0.0.1:{_metaHost.BoundPort}"],
            DataDir: _dataDir,
            TokenKey: TokenKey,
            CapacityBytes: 10L * 1024 * 1024 * 1024);

        // Pre-seed one live chunk in both Metadata and DataServer, and one orphan chunk only on DataServer
        var liveData = "live chunk bytes"u8.ToArray();
        var orphanData = "orphan chunk bytes"u8.ToArray();
        var liveWrite = await _storage.WriteChunkAsync("c-live-1", liveData);
        await _storage.WriteChunkAsync("c-orphan-1", orphanData);

        await _store.SubmitAsync(new RegisterDataServer("ds-restart-1", "127.0.0.1:7001", 100000, 100000, DateTime.UtcNow));
        await _store.SubmitAsync(new CommandBeginUpload(
            "up-live", "item-live", "root", "live.txt", "admin", liveData.Length, 0, 4096,
            new ValueList<PlannedChunk>([new PlannedChunk(0, "c-live-1", new ValueList<string>(["127.0.0.1:7001"]))]),
            DateTime.UtcNow));
        await _store.SubmitAsync(new CommandCommitUpload(
            "up-live",
            new ValueList<ChecksumInfo>([new ChecksumInfo("c-live-1", liveWrite.Size, liveWrite.Sha256)]),
            KeepVersions: 5,
            DateTime.UtcNow));

        // Simulate DataServer startup/restart connecting with HeartbeatClient
        _heartbeatClient = new HeartbeatClient(dataConfig, _storage, reconnectDelay: TimeSpan.FromMilliseconds(50));
        await _heartbeatClient.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await _storage.GetChunkCountAsync() != 1)
        {
            await Task.Delay(25);
        }

        Assert.True(_heartbeatClient.IsRegistered);
        var remaining = await _storage.ListChunksAsync();
        Assert.Single(remaining);
        Assert.Equal("c-live-1", remaining[0].ChunkId);
    }

    [Fact]
    public async Task ChunkReport_DuringInFlightUpload_PreservesUncommittedUploadChunks()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);
        Assert.NotNull(_metaHost);
        Assert.NotNull(_dataHost);
        Assert.NotNull(_store);
        Assert.NotNull(_heartbeatClient);

        using var metaTcp = new TcpClient();
        await metaTcp.ConnectAsync("127.0.0.1", _metaHost.BoundPort);
        await using var metaStream = metaTcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(metaStream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));

        await FrameCodec.WriteMessageAsync(metaStream, MessageType.Login, new Login(Guid.NewGuid().ToString("D"), "admin", "admin-pass-123"));
        var loginRes = await FrameCodec.ReadMessageAsync<LoginResponse>(metaStream, MessageType.LoginResponse);
        Assert.NotNull(loginRes);

        var payload = "hello"u8.ToArray();
        await FrameCodec.WriteMessageAsync(metaStream, MessageType.CreateUpload,
            new CreateUpload(Guid.NewGuid().ToString("D"), loginRes.Session, "/in-flight.txt", payload.Length, 0));
        var createRes = await FrameCodec.ReadMessageAsync<CreateUploadResponse>(metaStream, MessageType.CreateUploadResponse);
        Assert.NotNull(createRes);

        var inFlightChunkId = createRes.Chunks[0].ChunkId;
        await WriteChunkToDataServerAsync(createRes.Chunks[0], payload);
        await _storage.WriteChunkAsync("c-stale-orphan", "orphan"u8.ToArray());

        // In-flight chunk must be considered live / known by metadata store
        Assert.True(_store.IsChunkLive(inFlightChunkId));
        Assert.Equal(["c-stale-orphan"], _store.GetUnknownChunkIds([inFlightChunkId, "c-stale-orphan"]));

        // Restart HeartbeatClient to trigger Register + ChunkReport while upload is uncommitted
        await _heartbeatClient.DisposeAsync();
        var dataConfig = new DataServerConfig(
            NodeRole: "data",
            NodeId: "ds-gc-1",
            ListenPort: _dataHost.BoundPort,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: [$"127.0.0.1:{_metaHost.BoundPort}"],
            DataDir: _dataDir,
            TokenKey: TokenKey,
            CapacityBytes: 10L * 1024 * 1024 * 1024);
        _heartbeatClient = new HeartbeatClient(dataConfig, _storage, reconnectDelay: TimeSpan.FromMilliseconds(50));
        await _heartbeatClient.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await _storage.GetChunkCountAsync() != 1)
        {
            await Task.Delay(25);
        }

        // Orphan chunk deleted, in-flight upload chunk preserved
        var remaining = await _storage.ListChunksAsync();
        Assert.Single(remaining);
        Assert.Equal(inFlightChunkId, remaining[0].ChunkId);

        // CommitUpload & subsequent DownloadFileAsync must succeed without data loss
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        await FrameCodec.WriteMessageAsync(metaStream, MessageType.CommitUpload,
            new Dfs.Shared.Messages.CommitUpload(
                Guid.NewGuid().ToString("D"),
                loginRes.Session,
                createRes.UploadId,
                new ValueList<ChecksumInfo>([new ChecksumInfo(inFlightChunkId, payload.Length, sha)])));
        var commitRes = await FrameCodec.ReadMessageAsync<CommitUploadResponse>(metaStream, MessageType.CommitUploadResponse);
        Assert.NotNull(commitRes);

        using var dlStream = new MemoryStream();
        await _client.DownloadFileAsync("/in-flight.txt", dlStream);
        Assert.Equal(payload, dlStream.ToArray());
    }

    [Fact]
    public async Task DeleteItem_SendsDeleteChunkToDataServer_AndReclaimsDiskSpace()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);
        Assert.NotNull(_metaHost);

        await _client.UploadFileAsync("/to-delete.txt", new MemoryStream("delete me"u8.ToArray()), baseVersion: 0);
        Assert.Equal(1, await _storage.GetChunkCountAsync());

        await _client.DeleteItemAsync("/to-delete.txt");
        await _metaHost.GarbageCollector.FlushAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await _storage.GetChunkCountAsync() != 0)
        {
            await Task.Delay(25);
        }

        Assert.Equal(0, await _storage.GetChunkCountAsync());
    }

    [Fact]
    public async Task KeepVersionsPruning_SendsDeleteChunkToDataServerForOldVersions()
    {
        await InitializeClusterAsync(keepVersions: 1);
        Assert.NotNull(_client);
        Assert.NotNull(_metaHost);

        await _client.UploadFileAsync("/rolling.txt", new MemoryStream("version 1"u8.ToArray()), baseVersion: 0);
        await _client.UploadFileAsync("/rolling.txt", new MemoryStream("version 2"u8.ToArray()), baseVersion: 1);
        await _metaHost.GarbageCollector.FlushAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await _storage.GetChunkCountAsync() != 1)
        {
            await Task.Delay(25);
        }

        Assert.Equal(1, await _storage.GetChunkCountAsync());
    }

    [Fact]
    public async Task AbortUpload_AndExpiredUploadTimeout_SendDeleteChunkToDataServer()
    {
        var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        await InitializeClusterAsync(keepVersions: 5, uploadTimeoutMinutes: 30, timeProvider: fakeTime);
        Assert.NotNull(_metaHost);
        Assert.NotNull(_dataHost);

        using var metaTcp = new TcpClient();
        await metaTcp.ConnectAsync("127.0.0.1", _metaHost.BoundPort);
        await using var metaStream = metaTcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(metaStream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));

        await FrameCodec.WriteMessageAsync(metaStream, MessageType.Login, new Login(Guid.NewGuid().ToString("D"), "admin", "admin-pass-123"));
        var loginRes = await FrameCodec.ReadMessageAsync<LoginResponse>(metaStream, MessageType.LoginResponse);
        Assert.NotNull(loginRes);

        // 1. Explicit AbortUpload reclaims written chunk
        var abortCreateReq = new CreateUpload(Guid.NewGuid().ToString("D"), loginRes.Session, "/aborted.txt", 5, 0);
        await FrameCodec.WriteMessageAsync(metaStream, MessageType.CreateUpload, abortCreateReq);
        var abortCreateRes = await FrameCodec.ReadMessageAsync<CreateUploadResponse>(metaStream, MessageType.CreateUploadResponse);
        Assert.NotNull(abortCreateRes);

        await WriteChunkToDataServerAsync(abortCreateRes.Chunks[0], "12345"u8.ToArray());
        Assert.Equal(1, await _storage.GetChunkCountAsync());

        await FrameCodec.WriteMessageAsync(metaStream, MessageType.AbortUpload, new AbortUploadRequest(Guid.NewGuid().ToString("D"), loginRes.Session, abortCreateRes.UploadId));
        await FrameCodec.ReadMessageAsync<AbortUploadResponse>(metaStream, MessageType.AbortUploadResponse);
        await _metaHost.GarbageCollector.FlushAsync();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && await _storage.GetChunkCountAsync() != 0)
        {
            await Task.Delay(25);
        }
        Assert.Equal(0, await _storage.GetChunkCountAsync());

        // 2. Abandoned upload expires after timeout and reclaims written chunk
        var expiredCreateReq = new CreateUpload(Guid.NewGuid().ToString("D"), loginRes.Session, "/expired.txt", 5, 0);
        await FrameCodec.WriteMessageAsync(metaStream, MessageType.CreateUpload, expiredCreateReq);
        var expiredCreateRes = await FrameCodec.ReadMessageAsync<CreateUploadResponse>(metaStream, MessageType.CreateUploadResponse);
        Assert.NotNull(expiredCreateRes);

        await WriteChunkToDataServerAsync(expiredCreateRes.Chunks[0], "abcde"u8.ToArray());
        Assert.Equal(1, await _storage.GetChunkCountAsync());

        fakeTime.Advance(TimeSpan.FromMinutes(31));
        var abortedCount = await _metaHost.CollectExpiredUploadsAsync();
        Assert.Equal(1, abortedCount);
        Assert.Null(await _store!.FindUploadAsync(expiredCreateRes.UploadId));

        await _metaHost.GarbageCollector.FlushAsync();
        Assert.Equal(0, await _storage.GetChunkCountAsync());
    }

    private async Task WriteChunkToDataServerAsync(UploadChunk chunk, byte[] payload)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _dataHost!.BoundPort);
        await using var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));
        var header = new WriteChunk(Guid.NewGuid().ToString("D"), chunk.ChunkId, chunk.Token, payload.Length);
        await FrameCodec.WriteChunkFrameAsync(stream, MessageType.WriteChunk, header, payload);
        var resp = await FrameCodec.ReadMessageAsync<WriteChunkResponse>(stream, MessageType.WriteChunkResponse);
        Assert.NotNull(resp);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
        if (_heartbeatClient is not null) await _heartbeatClient.DisposeAsync();
        if (_dataHost is not null) await _dataHost.DisposeAsync();
        if (_metaHost is not null) await _metaHost.DisposeAsync();
        _store?.Dispose();
        _storage.Dispose();
        try
        {
            if (Directory.Exists(_metaDir)) Directory.Delete(_metaDir, recursive: true);
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
