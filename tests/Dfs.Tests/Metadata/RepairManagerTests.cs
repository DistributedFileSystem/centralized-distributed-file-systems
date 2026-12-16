using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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

namespace Dfs.Tests.Metadata;

public sealed class RepairManagerTests : IAsyncDisposable
{
    private const string TokenKey = "0123456789abcdef0123456789abcdef";
    private readonly List<string> _tempDirs = new();
    private readonly List<IAsyncDisposable> _disposables = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _disposables)
            await d.DisposeAsync();
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CopyChunk_TransfersAndVerifiesChunkBetweenDataServers()
    {
        var (source, sourceStorage) = await StartDataServerAsync("ds-src");
        var (target, targetStorage) = await StartDataServerAsync("ds-dst");
        var payload = Encoding.UTF8.GetBytes("chunk bytes copied over CopyChunk RPC");
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        await sourceStorage.WriteChunkAsync("c-copy-1", payload);

        var signer = new DataTokenSigner(TokenKey);
        var sourceAddr = $"127.0.0.1:{source.BoundPort}";
        var copyToken = signer.SignCopy("c-copy-1", sourceAddr, expectedSha);

        var response = await SendCopyChunkAsync(
            target.BoundPort,
            new CopyChunk(Guid.NewGuid().ToString("D"), "c-copy-1",
                sourceAddr, expectedSha, copyToken));

        Assert.Equal("c-copy-1", response.ChunkId);
        Assert.Equal(payload.Length, response.Size);
        Assert.Equal(expectedSha, response.Sha256);

        var stored = await targetStorage.ReadChunkAsync("c-copy-1");
        Assert.Equal(payload, stored.Data);
    }

    [Fact]
    public async Task CopyChunk_HandlesValidationChecksumMismatchMissingAndUnreachableErrors()
    {
        var (source, sourceStorage) = await StartDataServerAsync("ds-src");
        var (target, targetStorage) = await StartDataServerAsync("ds-dst");
        var payload = Encoding.UTF8.GetBytes("real content");
        var actualSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var wrongSha = new string('0', 64);
        await sourceStorage.WriteChunkAsync("c-real", payload);

        var signer = new DataTokenSigner(TokenKey);
        var sourceAddr = $"127.0.0.1:{source.BoundPort}";

        // 1. Checksum mismatch -> Internal, chunk NOT saved on target
        var mismatchToken = signer.SignCopy("c-real", sourceAddr, wrongSha);
        var mismatchEx = await Assert.ThrowsAsync<DfsException>(() => SendCopyChunkAsync(
            target.BoundPort,
            new CopyChunk(Guid.NewGuid().ToString("D"), "c-real",
                sourceAddr, wrongSha, mismatchToken)));
        Assert.Equal(ErrorCode.Internal, mismatchEx.Code);
        Assert.DoesNotContain(await targetStorage.ListChunksAsync(), c => c.ChunkId == "c-real");

        // 2. Source missing chunk -> NotFound
        var missingToken = signer.SignCopy("c-missing", sourceAddr, actualSha);
        var missingEx = await Assert.ThrowsAsync<DfsException>(() => SendCopyChunkAsync(
            target.BoundPort,
            new CopyChunk(Guid.NewGuid().ToString("D"), "c-missing",
                sourceAddr, actualSha, missingToken)));
        Assert.Equal(ErrorCode.NotFound, missingEx.Code);

        // 3. Unreachable source -> Unavailable
        var unreachableToken = signer.SignCopy("c-real", "127.0.0.1:1", actualSha);
        var unreachableEx = await Assert.ThrowsAsync<DfsException>(() => SendCopyChunkAsync(
            target.BoundPort,
            new CopyChunk(Guid.NewGuid().ToString("D"), "c-real",
                "127.0.0.1:1", actualSha, unreachableToken)));
        Assert.Equal(ErrorCode.Unavailable, unreachableEx.Code);

        // 4. Expired token -> TokenExpired
        var expiredSigner = new DataTokenSigner(TokenKey, new FixedTimeProvider(DateTimeOffset.UtcNow.AddHours(-1)));
        var expiredToken = expiredSigner.SignCopy("c-real", sourceAddr, actualSha);
        var expiredEx = await Assert.ThrowsAsync<DfsException>(() => SendCopyChunkAsync(
            target.BoundPort,
            new CopyChunk(Guid.NewGuid().ToString("D"), "c-real",
                sourceAddr, actualSha, expiredToken)));
        Assert.Equal(ErrorCode.TokenExpired, expiredEx.Code);

        // 5. Malformed request -> BadRequest
        var badToken = signer.SignCopy("c-real", "invalid-address", "not-hex");
        var badEx = await Assert.ThrowsAsync<DfsException>(() => SendCopyChunkAsync(
            target.BoundPort,
            new CopyChunk(Guid.NewGuid().ToString("D"), "c-real",
                "invalid-address", "not-hex", badToken)));
        Assert.Equal(ErrorCode.BadRequest, badEx.Code);
    }

    [Fact]
    public async Task RepairManager_PrioritizesOneReplicaChunks_AndBoundsConcurrency()
    {
        var dir = CreateTempDir();
        using var store = new MetadataStore(
            Path.Combine(dir, "oplog.jsonl"),
            Path.Combine(dir, "metadata.db"),
            Path.Combine(dir, "snapshots"));
        var now = DateTime.UtcNow;

        await RegisterServerAsync(store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(store, "ds-2", "192.168.10.12:7001", now);
        await RegisterServerAsync(store, "ds-3", "192.168.10.13:7001", now);
        await RegisterServerAsync(store, "ds-4", "192.168.10.14:7001", now);

        // c-two has 2 alive replicas; c-one-a and c-one-b have only 1 alive replica
        await SeedFileChunksAsync(store, "/priority.bin",
        [
            ("c-two", 64, ["ds-1", "ds-2"]),
            ("c-one-a", 64, ["ds-1"]),
            ("c-one-b", 64, ["ds-2"]),
        ], now);

        var dispatchOrder = new List<string>();
        var orderLock = new object();
        var active = 0;
        var maxObserved = 0;

        var signer = new DataTokenSigner(TokenKey);
        await using var manager = new RepairManager(
            store,
            signer,
            isLeader: () => true,
            getUnderReplicatedChunks: rf => store.GetUnderReplicatedChunks(rf),
            replicationFactor: 3,
            allowSameHostReplicas: false,
            maxConcurrentRepairs: 2,
            sendCopyChunk: async (target, req, ct) =>
            {
                lock (orderLock)
                {
                    dispatchOrder.Add(req.ChunkId);
                }

                var current = Interlocked.Increment(ref active);
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxObserved);
                    if (current <= prevMax) break;
                }
                while (Interlocked.CompareExchange(ref maxObserved, current, prevMax) != prevMax);

                await Task.Delay(50, ct);
                Interlocked.Decrement(ref active);
                return new CopyChunkResponse(req.RequestId, req.ChunkId, 64, req.ExpectedSha256);
            });

        var repaired = await manager.RepairOnceAsync();

        Assert.Equal(3, repaired);
        Assert.InRange(maxObserved, 1, 2);
        // Both 1-replica chunks must be dispatched before the 2-replica chunk
        Assert.Equal(new[] { "c-one-a", "c-one-b" }, dispatchOrder.Take(2).OrderBy(x => x).ToArray());
        Assert.Equal("c-two", dispatchOrder[2]);
    }

    [Fact]
    public async Task RepairManager_RespectsDistinctHosts_AndSkipsWhenFollowerOrCopyFails()
    {
        var dir = CreateTempDir();
        using var store = new MetadataStore(
            Path.Combine(dir, "oplog.jsonl"),
            Path.Combine(dir, "metadata.db"),
            Path.Combine(dir, "snapshots"));
        var now = DateTime.UtcNow;

        await RegisterServerAsync(store, "ds-1", "192.168.10.11:7001", now);
        // Same host as ds-1 (192.168.10.11) -> must NOT be picked when allowSameHostReplicas=false
        await RegisterServerAsync(store, "ds-same", "192.168.10.11:7002", now, freeBytes: 500_000_000);
        // Distinct host with slightly lower freeBytes -> MUST be picked
        await RegisterServerAsync(store, "ds-distinct", "192.168.10.12:7001", now, freeBytes: 100_000_000);

        await SeedFileChunksAsync(store, "/placement.bin", [("c-host", 64, ["ds-1"])], now);

        var isLeader = false;
        var chosenTargets = new List<string>();
        var shouldFailCopy = false;

        var signer = new DataTokenSigner(TokenKey);
        await using var manager = new RepairManager(
            store,
            signer,
            isLeader: () => isLeader,
            getUnderReplicatedChunks: rf => store.GetUnderReplicatedChunks(rf),
            replicationFactor: 2,
            allowSameHostReplicas: false,
            maxConcurrentRepairs: 2,
            sendCopyChunk: (target, req, _) =>
            {
                if (shouldFailCopy)
                    throw new DfsException(ErrorCode.Unavailable, "Simulated copy failure");
                chosenTargets.Add(target.NodeId);
                return Task.FromResult(new CopyChunkResponse(req.RequestId, req.ChunkId, 64, req.ExpectedSha256));
            });

        // Follower must do nothing
        Assert.Equal(0, await manager.RepairOnceAsync());
        Assert.Empty(chosenTargets);

        // Failed copy must not commit AddChunkLocation
        isLeader = true;
        shouldFailCopy = true;
        Assert.Equal(0, await manager.RepairOnceAsync());
        var locAfterFail = Assert.Single(await store.GetVersionChunkLocationsAsync(
            (await store.FindItemByPathAsync("/placement.bin"))!.Id, 1));
        Assert.Equal(["ds-1"], locAfterFail.ServerIds);

        // Successful copy picks ds-distinct (not ds-same) and commits AddChunkLocation
        shouldFailCopy = false;
        Assert.Equal(1, await manager.RepairOnceAsync());
        Assert.Equal(["ds-distinct"], chosenTargets);
        var locAfterSuccess = Assert.Single(await store.GetVersionChunkLocationsAsync(
            (await store.FindItemByPathAsync("/placement.bin"))!.Id, 1));
        Assert.Equal(["ds-1", "ds-distinct"], locAfterSuccess.ServerIds.Order().ToArray());
    }

    [Fact]
    public async Task EndToEnd_MetadataRepairManager_RestoresDeadReplicaViaRealCopyChunk()
    {
        var metaDir = CreateTempDir();
        var metaConfig = new MetadataServerConfig(
            NodeRole: "metadata", NodeId: "m-repair-test", ListenPort: 0,
            AdvertiseHost: "127.0.0.1", MetadataEndpoints: ["127.0.0.1:0"],
            DataDir: metaDir, TokenKey: TokenKey,
            AdminUser: "admin", AdminPassword: "AdminPassword123!",
            ReplicationFactor: 3, AllowSameHostReplicas: true);

        var host = new MetadataServerHost(metaConfig);
        _disposables.Add(host);
        await host.StartAsync();

        var (ds1, s1) = await StartDataServerAsync("ds-1");
        var (ds2, s2) = await StartDataServerAsync("ds-2");
        var (ds3, s3) = await StartDataServerAsync("ds-3");
        var (ds4, s4) = await StartDataServerAsync("ds-4");

        var now = DateTime.UtcNow;
        await RegisterServerAsync(host.Store, "ds-1", $"127.0.0.1:{ds1.BoundPort}", now);
        await RegisterServerAsync(host.Store, "ds-2", $"127.0.0.1:{ds2.BoundPort}", now);
        await RegisterServerAsync(host.Store, "ds-3", $"127.0.0.1:{ds3.BoundPort}", now);
        await RegisterServerAsync(host.Store, "ds-4", $"127.0.0.1:{ds4.BoundPort}", now);

        var payload = Encoding.UTF8.GetBytes("replicated bytes needing self-healing repair");
        await s1.WriteChunkAsync("c-heal", payload);
        await s2.WriteChunkAsync("c-heal", payload);
        await s3.WriteChunkAsync("c-heal", payload);

        var file = await SeedFileChunksAsync(host.Store, "/heal.bin",
            [("c-heal", payload.Length, ["ds-1", "ds-2", "ds-3"])], now, payload);

        // ds-3 dies (missed heartbeats)
        await RegisterServerAsync(host.Store, "ds-1", $"127.0.0.1:{ds1.BoundPort}", now.AddSeconds(20));
        await RegisterServerAsync(host.Store, "ds-2", $"127.0.0.1:{ds2.BoundPort}", now.AddSeconds(20));
        await RegisterServerAsync(host.Store, "ds-4", $"127.0.0.1:{ds4.BoundPort}", now.AddSeconds(20));
        Assert.Equal(1, ((MetadataStore)host.Store).MarkDeadServers(now.AddSeconds(10)));

        var repaired = await host.RepairManager.RepairOnceAsync();
        Assert.Equal(1, repaired);

        Assert.Contains(await s4.ListChunksAsync(), c => c.ChunkId == "c-heal");
        Assert.Equal(payload, (await s4.ReadChunkAsync("c-heal")).Data);

        var client = new DfsClient($"127.0.0.1:{host.BoundPort}");
        _disposables.Add(client);
        await client.LoginAsync("admin", "AdminPassword123!");
        var status = await client.GetReplicationStatusAsync(file.Id);
        Assert.Equal(ReplicationHealth.Healthy, status.Status);
        Assert.Equal(3, status.Chunks[0].AliveReplicas);
        Assert.Contains(status.Chunks[0].Replicas, r => r.NodeId == "ds-4" && r.Status == DataServerStatus.Alive);
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dfs-repair-test-" + Guid.NewGuid().ToString("N"));
        _tempDirs.Add(dir);
        return dir;
    }

    private async Task<(DataServerHost Host, ChunkStorage Storage)> StartDataServerAsync(string nodeId)
    {
        var dir = CreateTempDir();
        var storage = new ChunkStorage(dir);
        var config = new DataServerConfig(
            NodeRole: "data", NodeId: nodeId, ListenPort: 0, AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: ["127.0.0.1:0"], DataDir: dir, TokenKey: TokenKey,
            CapacityBytes: 100L * 1024 * 1024);
        var host = new DataServerHost(config, storage);
        _disposables.Add(host);
        await host.StartAsync();
        return (host, storage);
    }

    private static async Task<CopyChunkResponse> SendCopyChunkAsync(int targetPort, CopyChunk request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", targetPort);
        await using var stream = client.GetStream();
        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Metadata);
        await HandshakeHandler.ClientHandshakeAsync(stream, hello);
        await FrameCodec.WriteMessageAsync(stream, MessageType.CopyChunk, request);
        return (await FrameCodec.ReadMessageAsync<CopyChunkResponse>(stream, MessageType.CopyChunkResponse))!;
    }

    private static async Task RegisterServerAsync(
        IMetadataStore store, string nodeId, string address, DateTime at, long freeBytes = 90L * 1024 * 1024)
    {
        var res = await store.SubmitAsync(new RegisterDataServer(nodeId, address, 100L * 1024 * 1024, freeBytes, at));
        Assert.True(res.Success, res.Message);
    }

    private static async Task<ItemInfo> SeedFileChunksAsync(
        IMetadataStore store,
        string path,
        (string ChunkId, long Size, string[] ServerIds)[] chunks,
        DateTime now,
        byte[]? rawData = null)
    {
        var itemId = "i-" + Guid.NewGuid().ToString("N")[..8];
        var name = Path.GetFileName(path);
        var totalSize = chunks.Sum(c => c.Size);
        var serverById = (await store.ListDataServersAsync()).ToDictionary(s => s.NodeId, StringComparer.Ordinal);
        var planned = new List<PlannedChunk>(chunks.Length);
        var checksums = new List<ChecksumInfo>(chunks.Length);

        for (var i = 0; i < chunks.Length; i++)
        {
            var (chunkId, size, serverIds) = chunks[i];
            var addresses = serverIds.Select(id => serverById[id].Address).ToList();
            planned.Add(new PlannedChunk(i, chunkId, new ValueList<string>(addresses)));
            var data = rawData ?? Encoding.UTF8.GetBytes(chunkId);
            var sha = Convert.ToHexStringLower(SHA256.HashData(data));
            checksums.Add(new ChecksumInfo(chunkId, size, sha));
        }

        var chunkSize = chunks.Length > 1 ? (int)chunks[0].Size : 4 * 1024 * 1024;
        var uploadId = "up-" + Guid.NewGuid().ToString("N")[..8];
        var begin = await store.SubmitAsync(new BeginUpload(
            uploadId, itemId, "root", name, "u-admin", totalSize, 0, chunkSize,
            new ValueList<PlannedChunk>(planned), now));
        Assert.True(begin.Success, begin.Message);

        var commit = await store.SubmitAsync(new Dfs.Shared.Commands.CommitUpload(uploadId, new ValueList<ChecksumInfo>(checksums), 5, now));
        Assert.True(commit.Success, commit.Message);

        return (await store.FindItemByIdAsync(itemId))!;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
