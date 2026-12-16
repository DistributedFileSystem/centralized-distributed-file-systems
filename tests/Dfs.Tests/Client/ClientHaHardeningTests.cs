using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dfs.Client.Core;
using Dfs.DataServer.Config;
using Dfs.DataServer.Hosting;
using Dfs.DataServer.Storage;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Tests.Client;

public sealed class ClientHaHardeningTests : IAsyncDisposable
{
    private const string TokenKey = "ha-hardening-client-token-secret-key-987654";
    private readonly string _tempDir;
    private readonly List<IAsyncDisposable> _asyncDisposables = [];
    private readonly List<IDisposable> _disposables = [];

    public ClientHaHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dfs-ha-client-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private async Task<(MetadataStore Store, MetadataServerHost MetaHost, ChunkStorage Storage, DataServerHost DataHost, DataServerConfig DataConfig, DfsClient Client)>
        StartClusterAsync(int replicationFactor = 1, bool allowSameHostReplicas = true)
    {
        var metaDir = Path.Combine(_tempDir, $"meta-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(metaDir);
        Directory.CreateDirectory(dataDir);

        var metaConfig = new MetadataServerConfig(
            NodeRole: "metadata",
            NodeId: "meta-ha-test",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: ["127.0.0.1:7000"],
            DataDir: metaDir,
            TokenKey: TokenKey,
            AdminUser: "admin",
            AdminPassword: "admin-pass-123",
            ReplicationFactor: replicationFactor,
            AllowSameHostReplicas: allowSameHostReplicas);

        var store = new MetadataStore(metaConfig.OpLogPath, metaConfig.DatabasePath);
        _disposables.Add(store);

        var metaHost = new MetadataServerHost(metaConfig, store);
        _asyncDisposables.Add(metaHost);
        await metaHost.StartAsync();

        var storage = new ChunkStorage(dataDir, configuredCapacity: 50L * 1024 * 1024 * 1024);
        _disposables.Add(storage);

        var dataConfig = new DataServerConfig(
            NodeRole: "data",
            NodeId: "ds-ha-1",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: [$"127.0.0.1:{metaHost.BoundPort}"],
            DataDir: dataDir,
            TokenKey: TokenKey,
            CapacityBytes: 50L * 1024 * 1024 * 1024);

        var dataHost = new DataServerHost(dataConfig, storage);
        _asyncDisposables.Add(dataHost);
        await dataHost.StartAsync();

        await store.SubmitAsync(new RegisterDataServer(
            dataConfig.NodeId,
            $"127.0.0.1:{dataHost.BoundPort}",
            dataConfig.CapacityBytes,
            40L * 1024 * 1024 * 1024,
            DateTime.UtcNow));

        var client = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{metaHost.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(10)
        });
        _asyncDisposables.Add(client);
        await client.LoginAsync(metaConfig.AdminUser, metaConfig.AdminPassword);

        return (store, metaHost, storage, dataHost, dataConfig, client);
    }

    [Fact]
    public async Task SeekableStream_MultiChunkUploadAndDownload_StreamsChunksDirectlyWithoutFullBuffering()
    {
        var (_, _, _, _, _, client) = await StartClusterAsync();

        const int prefixSize = 257;
        const int payloadSize = 9 * 1024 * 1024;
        var prefix = RandomNumberGenerator.GetBytes(prefixSize);
        var payload = RandomNumberGenerator.GetBytes(payloadSize);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var srcPath = Path.Combine(_tempDir, "upload-source.bin");
        await using (var initFs = File.Create(srcPath))
        {
            await initFs.WriteAsync(prefix);
            await initFs.WriteAsync(payload);
        }

        await using var rawSrc = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        rawSrc.Seek(prefixSize, SeekOrigin.Begin);
        using var trackingSrc = new TrackingStream(rawSrc, canSeek: true);

        var uploadReports = new List<(long Transferred, long Total)>();
        var commit = await client.UploadFileAsync(
            "/ha-seekable-9mb.bin",
            trackingSrc,
            baseVersion: 0,
            progress: new InlineProgress<(long, long)>(uploadReports.Add));

        Assert.Equal(1, commit.Version);
        Assert.Equal(payloadSize, commit.Item.Size);
        Assert.Equal(prefixSize + payloadSize, trackingSrc.Position);
        Assert.True(trackingSrc.SeekCount >= 3, $"Expected per-chunk seeks (>=3), got {trackingSrc.SeekCount}.");
        Assert.True(trackingSrc.MaxSingleReadBytes <= 4 * 1024 * 1024, $"Expected chunk-sized reads, saw {trackingSrc.MaxSingleReadBytes}.");
        Assert.Equal((payloadSize, payloadSize), uploadReports[^1]);

        var dstPath = Path.Combine(_tempDir, "download-dest.bin");
        await using var rawDst = new FileStream(dstPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, useAsync: true);
        await rawDst.WriteAsync(prefix);
        using var trackingDst = new TrackingStream(rawDst, canSeek: true);

        var downloadReports = new List<(long Transferred, long Total)>();
        await client.DownloadFileAsync(
            "/ha-seekable-9mb.bin",
            trackingDst,
            version: 0,
            progress: new InlineProgress<(long, long)>(downloadReports.Add));

        Assert.Equal(prefixSize + payloadSize, trackingDst.Position);
        Assert.True(trackingDst.SeekCount >= 3, $"Expected direct offset seeks (>=3), got {trackingDst.SeekCount}.");
        Assert.True(trackingDst.MaxSingleWriteBytes <= 4 * 1024 * 1024, $"Expected chunk-sized writes, saw {trackingDst.MaxSingleWriteBytes}.");
        Assert.Equal((payloadSize, payloadSize), downloadReports[^1]);

        rawDst.Seek(0, SeekOrigin.Begin);
        var actualAll = new byte[prefixSize + payloadSize];
        await rawDst.ReadExactlyAsync(actualAll);
        Assert.Equal(prefix, actualAll[..prefixSize]);
        var actualPayload = actualAll[prefixSize..];
        Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(actualPayload)));
        Assert.Equal(payload, actualPayload);
    }

    [Fact]
    public async Task SeekableStream_UploadRetryOnPipelineWriteUnavailable_SeeksAndCommitsCleanly()
    {
        var (store, _, _, _, dataConfig, client) = await StartClusterAsync(replicationFactor: 3, allowSameHostReplicas: true);

        var dir2 = Path.Combine(_tempDir, "retry-ds2");
        var dir3 = Path.Combine(_tempDir, "retry-ds3");
        Directory.CreateDirectory(dir2);
        Directory.CreateDirectory(dir3);

        var storage2 = new ChunkStorage(dir2, configuredCapacity: 100L * 1024 * 1024);
        var storage3 = new ChunkStorage(dir3, configuredCapacity: 100L * 1024 * 1024);
        _disposables.Add(storage2);
        _disposables.Add(storage3);

        var host2 = new DataServerHost(dataConfig with { NodeId = "ds-ha-2", DataDir = dir2 }, storage2);
        var host3 = new DataServerHost(dataConfig with { NodeId = "ds-ha-3", DataDir = dir3 }, storage3);
        _asyncDisposables.Add(host2);
        _asyncDisposables.Add(host3);
        await host2.StartAsync();
        await host3.StartAsync();

        var futureHeartbeat = DateTime.UtcNow.AddMinutes(1);
        await store.SubmitAsync(new UpdateHeartbeat(dataConfig.NodeId, 40L * 1024 * 1024 * 1024, 0, futureHeartbeat));
        await store.SubmitAsync(new RegisterDataServer("ds-ha-2", $"127.0.0.1:{host2.BoundPort}",
            dataConfig.CapacityBytes, 30L * 1024 * 1024 * 1024, futureHeartbeat));
        await store.SubmitAsync(new RegisterDataServer("ds-ha-3", $"127.0.0.1:{host3.BoundPort}",
            dataConfig.CapacityBytes, 20L * 1024 * 1024 * 1024, futureHeartbeat));

        var brokenListener = new TcpListener(IPAddress.Loopback, 0);
        brokenListener.Start();
        try
        {
            var brokenPort = ((IPEndPoint)brokenListener.LocalEndpoint).Port;
            var brokenAddress = $"127.0.0.1:{brokenPort}";
            await store.SubmitAsync(new RegisterDataServer("ds-broken-ha", brokenAddress,
                100L * 1024 * 1024 * 1024, 35L * 1024 * 1024 * 1024, DateTime.UtcNow));

            const int prefixSize = 128;
            var payload = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
            var srcPath = Path.Combine(_tempDir, "retry-seekable.bin");
            await using (var initFs = File.Create(srcPath))
            {
                await initFs.WriteAsync(new byte[prefixSize]);
                await initFs.WriteAsync(payload);
            }

            await using var rawSrc = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            rawSrc.Seek(prefixSize, SeekOrigin.Begin);
            using var trackingSrc = new TrackingStream(rawSrc, canSeek: true);

            var uploadTask = client.UploadFileAsync("/ha-retry-seekable.bin", trackingSrc, baseVersion: 0);
            using var brokenConn = await brokenListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, store.MarkDeadServers(DateTime.UtcNow.AddSeconds(1)));
            brokenConn.Dispose();

            var committed = await uploadTask;
            Assert.Equal(1, committed.Version);
            Assert.Equal(payload.Length, committed.Item.Size);
            Assert.Equal(prefixSize + payload.Length, trackingSrc.Position);

            var chunks = await store.GetVersionChunksAsync(committed.Item.Id, committed.Version);
            Assert.Equal(2, chunks.Count);
            foreach (var chunk in chunks)
            {
                Assert.Equal(3, chunk.Servers.Count);
                Assert.DoesNotContain(brokenAddress, chunk.Servers);
            }

            using var verifyStream = new MemoryStream();
            await client.DownloadFileAsync("/ha-retry-seekable.bin", verifyStream);
            Assert.Equal(payload, verifyStream.ToArray());
        }
        finally
        {
            brokenListener.Stop();
        }
    }

    [Fact]
    public async Task NonSeekableStream_MultiChunkUploadAndDownload_FallbackWorksAccurately()
    {
        var (_, _, _, _, _, client) = await StartClusterAsync();

        var payload = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
        using var innerSrc = new MemoryStream(payload);
        using var nonSeekableSrc = new TrackingStream(innerSrc, canSeek: false);

        var commit = await client.UploadFileAsync("/ha-nonseekable-5mb.bin", nonSeekableSrc, baseVersion: 0);
        Assert.Equal(payload.Length, commit.Item.Size);

        using var innerDst = new MemoryStream();
        using var nonSeekableDst = new TrackingStream(innerDst, canSeek: false);

        await client.DownloadFileAsync("/ha-nonseekable-5mb.bin", nonSeekableDst, version: 0);
        Assert.Equal(0, nonSeekableDst.SeekCount);
        Assert.Equal(payload, innerDst.ToArray());
    }

    [Fact]
    public async Task DownloadFileAsync_WhenInitialReplicasUnavailable_AutoReOpensAndSucceedsFromRepairedReplica()
    {
        var (liveHost, chunkId, payload, sha256) = await StartDataServerWithChunkAsync("chunk-repaired-01", 256 * 1024);
        var liveEndpoint = $"127.0.0.1:{liveHost.BoundPort}";
        var deadEndpoint = $"127.0.0.1:{GetUnusedLoopbackPort()}";
        var tokenVerifier = new DataTokenVerifier(TokenKey);

        var openCalls = 0;
        var badReplicaReports = new ConcurrentBag<ReportBadReplica>();
        await using var fakeMeta = new FakeMetadataServer(
            onOpen: openReq =>
            {
                var call = Interlocked.Increment(ref openCalls);
                var servers = call == 1
                    ? new ValueList<string>([deadEndpoint])
                    : new ValueList<string>([liveEndpoint]);
                var token = tokenVerifier.CreateReadToken("user-1", chunkId, TimeSpan.FromMinutes(5));
                return new OpenResponse(
                    openReq.RequestId,
                    new ItemInfo("item-repaired", openReq.Path, "repaired.bin", ItemKind.File, payload.Length, "user-1", 1, DateTime.UtcNow),
                    Version: 1,
                    Size: payload.Length,
                    ChunkSize: 4 * 1024 * 1024,
                    Chunks: new ValueList<OpenChunk>([new OpenChunk(0, chunkId, payload.Length, sha256, servers, token)]));
            },
            onReportBadReplica: badReplicaReports.Add);
        await fakeMeta.StartAsync();

        await using var client = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{fakeMeta.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(3),
            RequestTimeout = TimeSpan.FromSeconds(5)
        });
        await client.LoginAsync("admin", "admin-pass");

        using var destination = new MemoryStream();
        await client.DownloadFileAsync("/repaired.bin", destination);

        Assert.Equal(2, Volatile.Read(ref openCalls));
        Assert.Equal(payload, destination.ToArray());
        Assert.Contains(badReplicaReports, r => r.Server == deadEndpoint && r.ChunkId == chunkId);
    }

    [Fact]
    public async Task DownloadFileAsync_WhenReadTokenExpired_AutoReOpensAndSucceedsWithFreshToken()
    {
        var (liveHost, chunkId, payload, sha256) = await StartDataServerWithChunkAsync("chunk-expired-01", 192 * 1024);
        var liveEndpoint = $"127.0.0.1:{liveHost.BoundPort}";
        var tokenVerifier = new DataTokenVerifier(TokenKey);

        var openCalls = 0;
        var badReplicaReports = new ConcurrentBag<ReportBadReplica>();
        await using var fakeMeta = new FakeMetadataServer(
            onOpen: openReq =>
            {
                var call = Interlocked.Increment(ref openCalls);
                var token = call == 1
                    ? tokenVerifier.CreateReadToken("user-1", chunkId, TimeSpan.FromMinutes(-10))
                    : tokenVerifier.CreateReadToken("user-1", chunkId, TimeSpan.FromMinutes(5));
                return new OpenResponse(
                    openReq.RequestId,
                    new ItemInfo("item-expired", openReq.Path, "expired.bin", ItemKind.File, payload.Length, "user-1", 1, DateTime.UtcNow),
                    Version: 1,
                    Size: payload.Length,
                    ChunkSize: 4 * 1024 * 1024,
                    Chunks: new ValueList<OpenChunk>([new OpenChunk(0, chunkId, payload.Length, sha256, new ValueList<string>([liveEndpoint]), token)]));
            },
            onReportBadReplica: badReplicaReports.Add);
        await fakeMeta.StartAsync();

        await using var client = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{fakeMeta.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(3),
            RequestTimeout = TimeSpan.FromSeconds(5)
        });
        await client.LoginAsync("admin", "admin-pass");

        using var destination = new MemoryStream();
        await client.DownloadFileAsync("/expired.bin", destination);

        Assert.Equal(2, Volatile.Read(ref openCalls));
        Assert.Equal(payload, destination.ToArray());
        Assert.Empty(badReplicaReports);
    }

    [Fact]
    public async Task DownloadFileAsync_WhenRefreshedReplicaAlsoUnavailable_CapsReOpenToSingleRefresh()
    {
        var deadEndpoint1 = $"127.0.0.1:{GetUnusedLoopbackPort()}";
        var deadEndpoint2 = $"127.0.0.1:{GetUnusedLoopbackPort()}";
        var tokenVerifier = new DataTokenVerifier(TokenKey);
        const string chunkId = "chunk-dead-01";
        var dummySha = Convert.ToHexStringLower(SHA256.HashData(new byte[64]));

        var openCalls = 0;
        await using var fakeMeta = new FakeMetadataServer(
            onOpen: openReq =>
            {
                var call = Interlocked.Increment(ref openCalls);
                var servers = call == 1
                    ? new ValueList<string>([deadEndpoint1])
                    : new ValueList<string>([deadEndpoint2]);
                var token = tokenVerifier.CreateReadToken("user-1", chunkId, TimeSpan.FromMinutes(5));
                return new OpenResponse(
                    openReq.RequestId,
                    new ItemInfo("item-dead", openReq.Path, "dead.bin", ItemKind.File, 64, "user-1", 1, DateTime.UtcNow),
                    Version: 1,
                    Size: 64,
                    ChunkSize: 4 * 1024 * 1024,
                    Chunks: new ValueList<OpenChunk>([new OpenChunk(0, chunkId, 64, dummySha, servers, token)]));
            });
        await fakeMeta.StartAsync();

        await using var client = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{fakeMeta.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(2),
            RequestTimeout = TimeSpan.FromSeconds(3)
        });
        await client.LoginAsync("admin", "admin-pass");

        using var destination = new MemoryStream();
        var ex = await Assert.ThrowsAsync<DfsException>(() => client.DownloadFileAsync("/dead.bin", destination));
        Assert.Equal(ErrorCode.Unavailable, ex.Code);
        Assert.Equal(2, Volatile.Read(ref openCalls));
    }

    [Fact]
    public void DockerComposeHa_ConfiguresHaReplicationRestartAdvertiseHostsCapacityAndHealthchecks()
    {
        var repoRoot = FindRepoRoot();
        var composePath = Path.Combine(repoRoot, "deploy", "docker-compose.ha.yml");
        Assert.True(File.Exists(composePath), $"Expected compose file at {composePath}");

        var yaml = File.ReadAllText(composePath);

        var anchorMatch = Regex.Match(yaml, @"^x-dfs-service:\s*&dfs-service\r?\n(?<body>(?:[ \t]+.*\r?\n)*)", RegexOptions.Multiline);
        Assert.True(anchorMatch.Success, "Missing x-dfs-service: &dfs-service anchor.");
        Assert.Contains("restart: unless-stopped", anchorMatch.Groups["body"].Value);

        foreach (var meta in new[] { "metadata-1", "metadata-2", "metadata-3" })
        {
            var block = ExtractServiceBlock(yaml, meta);
            Assert.Contains("REPLICATION_FACTOR: ${REPLICATION_FACTOR:-3}", block);
            Assert.DoesNotContain("REPLICATION_FACTOR: ${REPLICATION_FACTOR:-1}", block);
        }

        var advertisedDefaults = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i <= 5; i++)
        {
            var svcName = $"data-{i}";
            var port = 7000 + i;
            var block = ExtractServiceBlock(yaml, svcName);

            var advMatch = Regex.Match(block, @"ADVERTISE_HOST:\s*\$\{[^}]+:-([^}]+)\}");
            Assert.True(advMatch.Success, $"{svcName} must define ADVERTISE_HOST with a default container hostname.");
            var defaultHost = advMatch.Groups[1].Value.Trim();
            Assert.Equal(svcName, defaultHost);
            Assert.NotEqual("127.0.0.1", defaultHost);
            Assert.True(advertisedDefaults.Add(defaultHost), $"Duplicate ADVERTISE_HOST default '{defaultHost}'.");

            Assert.Contains("CAPACITY_BYTES: ${DATA_CAPACITY_BYTES:-10737418240}", block);
            Assert.Contains("RESERVED_HEADROOM_PERCENT: ${RESERVED_HEADROOM_PERCENT:-10}", block);
            Assert.Contains("healthcheck:", block);
            Assert.Contains($"/dev/tcp/127.0.0.1/{port}", block);
        }
    }

    private async Task<(DataServerHost Host, string ChunkId, byte[] Payload, string Sha256)> StartDataServerWithChunkAsync(string chunkId, int size)
    {
        var dataDir = Path.Combine(_tempDir, $"single-ds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var storage = new ChunkStorage(dataDir, configuredCapacity: 100L * 1024 * 1024);
        _disposables.Add(storage);

        var payload = RandomNumberGenerator.GetBytes(size);
        var writeResult = await storage.WriteChunkAsync(chunkId, payload);

        var config = new DataServerConfig(
            NodeRole: "data",
            NodeId: $"ds-{Guid.NewGuid():N}",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: ["127.0.0.1:7000"],
            DataDir: dataDir,
            TokenKey: TokenKey,
            CapacityBytes: 100L * 1024 * 1024);

        var host = new DataServerHost(config, storage);
        _asyncDisposables.Add(host);
        await host.StartAsync();

        return (host, chunkId, payload, writeResult.Sha256);
    }

    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dfs.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing Dfs.sln.");
    }

    private static string ExtractServiceBlock(string yaml, string serviceName)
    {
        var pattern = $@"^  {Regex.Escape(serviceName)}:\r?\n(?<body>(?:    .*\r?\n|\r?\n)*)";
        var match = Regex.Match(yaml, pattern, RegexOptions.Multiline);
        Assert.True(match.Success, $"Service '{serviceName}' not found in docker-compose.ha.yml.");
        return match.Groups["body"].Value;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _asyncDisposables)
        {
            try { await d.DisposeAsync(); } catch { }
        }
        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch { }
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

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class TrackingStream(Stream inner, bool canSeek) : Stream
    {
        private int _seekCount;
        private int _maxSingleReadBytes;
        private int _maxSingleWriteBytes;

        public int SeekCount => Volatile.Read(ref _seekCount);
        public int MaxSingleReadBytes => Volatile.Read(ref _maxSingleReadBytes);
        public int MaxSingleWriteBytes => Volatile.Read(ref _maxSingleWriteBytes);

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => canSeek && inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => CanSeek ? inner.Length : throw new NotSupportedException();
        public override long Position
        {
            get => CanSeek ? inner.Position : throw new NotSupportedException();
            set
            {
                if (!CanSeek) throw new NotSupportedException();
                Interlocked.Increment(ref _seekCount);
                inner.Position = value;
            }
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!CanSeek) throw new NotSupportedException();
            Interlocked.Increment(ref _seekCount);
            return inner.Seek(offset, origin);
        }

        public override void SetLength(long value) => inner.SetLength(value);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            RecordMax(ref _maxSingleReadBytes, read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            RecordMax(ref _maxSingleReadBytes, read);
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            RecordMax(ref _maxSingleWriteBytes, count);
            inner.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            RecordMax(ref _maxSingleWriteBytes, buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        private static void RecordMax(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                    break;
            }
        }
    }

    private sealed class FakeMetadataServer(
        Func<Open, OpenResponse> onOpen,
        Action<ReportBadReplica>? onReportBadReplica = null) : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private Task? _acceptLoop;

        public int BoundPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Task StartAsync()
        {
            _listener.Start();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
            return Task.CompletedTask;
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
        {
            using (tcp)
            await using (var stream = tcp.GetStream())
            {
                try
                {
                    var hello = await HandshakeHandler.ServerHandshakeAsync(stream, "fake-meta-1", NodeType.Metadata, ct).ConfigureAwait(false);
                    if (hello is null) return;

                    while (!ct.IsCancellationRequested)
                    {
                        var frame = await FrameCodec.ReadRawFrameAsync(stream, ct).ConfigureAwait(false);
                        if (frame is null) break;

                        switch (frame.Type)
                        {
                            case MessageType.Login:
                            {
                                var login = FrameSerialization.DeserializeJson<Login>(frame.Payload);
                                var resp = new LoginResponse(
                                    login.RequestId,
                                    "fake-session-token",
                                    DateTime.UtcNow.AddHours(1),
                                    new UserRef("user-1", login.Username),
                                    new ValueList<string>(["admin"]),
                                    new ValueList<string>(["file.read", "file.write"]));
                                await FrameCodec.WriteMessageAsync(stream, MessageType.LoginResponse, resp, ct).ConfigureAwait(false);
                                break;
                            }
                            case MessageType.Open:
                            {
                                var open = FrameSerialization.DeserializeJson<Open>(frame.Payload);
                                var resp = onOpen(open);
                                await FrameCodec.WriteMessageAsync(stream, MessageType.OpenResponse, resp, ct).ConfigureAwait(false);
                                break;
                            }
                            case MessageType.ReportBadReplica:
                            {
                                var report = FrameSerialization.DeserializeJson<ReportBadReplica>(frame.Payload);
                                onReportBadReplica?.Invoke(report);
                                await FrameCodec.WriteMessageAsync(stream, MessageType.ReportBadReplicaResponse, new ReportBadReplicaResponse(report.RequestId), ct).ConfigureAwait(false);
                                break;
                            }
                            case MessageType.Logout:
                            {
                                var logout = FrameSerialization.DeserializeJson<Logout>(frame.Payload);
                                await FrameCodec.WriteMessageAsync(stream, MessageType.LogoutResponse, new LogoutResponse(logout.RequestId), ct).ConfigureAwait(false);
                                break;
                            }
                            default:
                                return;
                        }
                    }
                }
                catch
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            if (_acceptLoop is not null)
            {
                try { await _acceptLoop.ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
        }
    }
}
