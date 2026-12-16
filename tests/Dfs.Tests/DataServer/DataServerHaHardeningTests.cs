using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Dfs.DataServer.Config;
using Dfs.DataServer.Hosting;
using Dfs.DataServer.Storage;
using Dfs.MetadataServer.Security;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;
using Microsoft.Data.Sqlite;

namespace Dfs.Tests.DataServer;

public sealed class DataServerHaHardeningTests : IDisposable
{
    private const string TokenKey = "ha-hardening-test-secret-key-0123456789";
    private readonly string _tempDir;

    public DataServerHaHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "dfs-ha-hardening-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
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

    [Fact]
    public void HA02_IndexDb_ConfiguredWithWalFullSynchronousAndBusyTimeout()
    {
        var dir = Path.Combine(_tempDir, "ha02-pragmas");
        using var storage = new ChunkStorage(dir, configuredCapacity: 10 * 1024 * 1024);

        var dbField = typeof(ChunkStorage).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(dbField);
        var conn = Assert.IsType<SqliteConnection>(dbField!.GetValue(storage));

        string QueryScalar(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
        }

        Assert.Equal("wal", QueryScalar("PRAGMA journal_mode;").ToLowerInvariant());
        Assert.Equal("2", QueryScalar("PRAGMA synchronous;")); // 2 == FULL
        Assert.Equal("5000", QueryScalar("PRAGMA busy_timeout;"));
    }

    [Fact]
    public async Task HA02_WriteChunkAsync_RollsBackNewChunkFile_WhenSqliteInsertFails()
    {
        var dir = Path.Combine(_tempDir, "ha02-rollback");
        using var storage = new ChunkStorage(dir, configuredCapacity: 10 * 1024 * 1024);

        var dbField = typeof(ChunkStorage).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic);
        var conn = Assert.IsType<SqliteConnection>(dbField!.GetValue(storage));
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TRIGGER fail_chunk_insert
                BEFORE INSERT ON chunks
                BEGIN
                    SELECT RAISE(ABORT, 'simulated index failure');
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        const string chunkId = "c-rollback-test-01";
        var data = RandomNumberGenerator.GetBytes(2048);

        await Assert.ThrowsAsync<SqliteException>(() => storage.WriteChunkAsync(chunkId, data));

        var finalPath = storage.GetChunkFilePath(chunkId);
        Assert.False(File.Exists(finalPath));
        Assert.Empty(Directory.EnumerateFiles(storage.ChunksDir, "*.tmp.*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task HA14_ReadChunkAsync_DetectsBitRot_AndThrowsInternalError()
    {
        var dir = Path.Combine(_tempDir, "ha14-bitrot");
        using var storage = new ChunkStorage(dir, configuredCapacity: 10 * 1024 * 1024);

        const string chunkId = "c-bitrot-01";
        var original = RandomNumberGenerator.GetBytes(4096);
        await storage.WriteChunkAsync(chunkId, original);

        // Corrupt 1 byte on disk
        var chunkPath = storage.GetChunkFilePath(chunkId);
        var corrupted = await File.ReadAllBytesAsync(chunkPath);
        corrupted[123] ^= 0xFF;
        await File.WriteAllBytesAsync(chunkPath, corrupted);

        var ex = await Assert.ThrowsAsync<DfsException>(() => storage.ReadChunkAsync(chunkId));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("integrity", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HA07_GetFreeBytesAsync_SubtractsHeadroomTempFilesAndIndexOverhead()
    {
        var dir = Path.Combine(_tempDir, "ha07-accounting");
        const long capacity = 200_000;
        const double headroomPercent = 10.0; // 20,000 bytes
        using var storage = new ChunkStorage(dir, configuredCapacity: capacity, reservedHeadroomPercent: headroomPercent);

        var initialFree = await storage.GetFreeBytesAsync();
        var indexOverhead = GetIndexFilesSize(storage.IndexPath);
        Assert.True(indexOverhead > 0);
        Assert.Equal(capacity - 20_000 - indexOverhead, initialFree);

        // Simulate an in-flight .tmp.* file inside ChunksDir
        var tmpDir = Path.Combine(storage.ChunksDir, "c-");
        Directory.CreateDirectory(tmpDir);
        var tmpFile = Path.Combine(tmpDir, "c-inflight.tmp.123456");
        await File.WriteAllBytesAsync(tmpFile, new byte[5_000]);

        var freeWithTmp = await storage.GetFreeBytesAsync();
        var indexOverheadAfter = GetIndexFilesSize(storage.IndexPath);
        Assert.Equal(capacity - 20_000 - indexOverheadAfter - 5_000, freeWithTmp);
    }

    [Fact]
    public async Task HA07_DataServerHost_RejectsWriteChunk_WhenExceedsEffectiveFree()
    {
        var dir = Path.Combine(_tempDir, "ha07-reject");
        const long capacity = 100_000;
        using var storage = new ChunkStorage(dir, configuredCapacity: capacity, reservedHeadroomPercent: 10.0);
        var config = new DataServerConfig(
            "data", "ds-ha07", 0, "127.0.0.1",
            new[] { "127.0.0.1:7000" }, dir, TokenKey,
            CapacityBytes: capacity, ReservedHeadroomPercent: 10.0);

        await using var host = new DataServerHost(config, storage);
        await host.StartAsync();

        var effectiveFree = await storage.GetFreeBytesAsync();
        Assert.True(effectiveFree > 0 && effectiveFree < capacity);

        var oversized = RandomNumberGenerator.GetBytes((int)effectiveFree + 1024);
        const string chunkId = "c-too-large-01";
        var token = new DataTokenSigner(TokenKey).Sign("test-user", chunkId, "w");

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = client.GetStream();

        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client);
        await HandshakeHandler.ClientHandshakeAsync(stream, hello);

        var writeHeader = new WriteChunk(Guid.NewGuid().ToString("D"), chunkId, token, oversized.Length, null);
        await FrameCodec.WriteChunkFrameAsync(stream, MessageType.WriteChunk, writeHeader, oversized);

        var ex = await Assert.ThrowsAsync<DfsException>(
            () => FrameCodec.ReadMessageAsync<WriteChunkResponse>(stream, MessageType.WriteChunkResponse));
        Assert.Equal(ErrorCode.Unavailable, ex.Code);
        Assert.Contains("Insufficient free space", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Ensure chunk was not written to disk
        Assert.False(File.Exists(storage.GetChunkFilePath(chunkId)));
        Assert.Equal(0, await storage.GetChunkCountAsync());
    }

    [Fact]
    public void HA07_DataServerConfig_FromEnvironment_DefaultsHeadroomTo10Percent()
    {
        var prevHeadroom = Environment.GetEnvironmentVariable("RESERVED_HEADROOM_PERCENT");
        var prevInterval = Environment.GetEnvironmentVariable("CHUNK_REPORT_INTERVAL_SECONDS");
        try
        {
            Environment.SetEnvironmentVariable("RESERVED_HEADROOM_PERCENT", null);
            Environment.SetEnvironmentVariable("CHUNK_REPORT_INTERVAL_SECONDS", null);

            var cfg = DataServerConfig.FromEnvironment();
            Assert.Equal(10.0, cfg.ReservedHeadroomPercent);
            Assert.Equal(300, cfg.ChunkReportIntervalSeconds);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RESERVED_HEADROOM_PERCENT", prevHeadroom);
            Environment.SetEnvironmentVariable("CHUNK_REPORT_INTERVAL_SECONDS", prevInterval);
        }
    }

    [Fact]
    public async Task HA10_HeartbeatClient_SendsPeriodicChunkReports_AndDeletesOrphans()
    {
        var dir = Path.Combine(_tempDir, "ha10-periodic-report");
        using var storage = new ChunkStorage(dir, configuredCapacity: 10 * 1024 * 1024);
        const string orphanChunkId = "c-orphan-periodic-01";
        await storage.WriteChunkAsync(orphanChunkId, new byte[] { 1, 2, 3, 4 });

        var chunkReportCount = 0;
        var secondReportReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(serverCts.Token);
            await using var stream = tcp.GetStream();
            await HandshakeHandler.ServerHandshakeAsync(stream, "meta-fake", NodeType.Metadata, serverCts.Token);

            while (!serverCts.IsCancellationRequested)
            {
                var frame = await FrameCodec.ReadRawFrameAsync(stream, serverCts.Token);
                if (frame is null) break;

                switch (frame.Type)
                {
                    case MessageType.Register:
                    {
                        var req = FrameSerialization.DeserializeJson<Register>(frame.Payload);
                        await FrameCodec.WriteMessageAsync(stream, MessageType.RegisterResponse,
                            new RegisterResponse(req.RequestId, 1), serverCts.Token);
                        break;
                    }
                    case MessageType.Heartbeat:
                    {
                        var req = FrameSerialization.DeserializeJson<Heartbeat>(frame.Payload);
                        await FrameCodec.WriteMessageAsync(stream, MessageType.HeartbeatResponse,
                            new HeartbeatResponse(req.RequestId), serverCts.Token);
                        break;
                    }
                    case MessageType.ChunkReport:
                    {
                        var req = FrameSerialization.DeserializeJson<ChunkReport>(frame.Payload);
                        var count = Interlocked.Increment(ref chunkReportCount);
                        // On 1st report, pretend unknown list is empty (missed during transient issue).
                        // On 2nd periodic report, instruct DataServer to delete the orphan chunk.
                        var unknowns = count >= 2
                            ? new ValueList<string>(new[] { orphanChunkId })
                            : new ValueList<string>(Array.Empty<string>());
                        await FrameCodec.WriteMessageAsync(stream, MessageType.ChunkReportResponse,
                            new ChunkReportResponse(req.RequestId, unknowns), serverCts.Token);
                        if (count >= 2)
                        {
                            secondReportReceived.TrySetResult(true);
                        }
                        break;
                    }
                }
            }
        });

        var config = new DataServerConfig(
            "data", "ds-ha10", 0, "127.0.0.1",
            new[] { $"127.0.0.1:{port}" }, dir, TokenKey,
            CapacityBytes: 10 * 1024 * 1024);

        await using var heartbeat = new HeartbeatClient(
            config,
            storage,
            reconnectDelay: TimeSpan.FromMilliseconds(100),
            requestTimeout: TimeSpan.FromSeconds(5),
            chunkReportInterval: TimeSpan.FromMilliseconds(200));

        await heartbeat.StartAsync();

        var completed = await Task.WhenAny(secondReportReceived.Task, Task.Delay(TimeSpan.FromSeconds(6)));
        Assert.Same(secondReportReceived.Task, completed);

        // Give DataServer a brief moment to execute DeleteChunksAsync after receiving 2nd report response
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (await storage.GetChunkCountAsync() > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(Volatile.Read(ref chunkReportCount) >= 2);
        Assert.Equal(0, await storage.GetChunkCountAsync());
        Assert.False(File.Exists(storage.GetChunkFilePath(orphanChunkId)));

        await heartbeat.StopAsync();
        serverCts.Cancel();
        try { await serverTask; } catch { }
    }

    [Fact]
    public async Task HA13_HandshakeTimeout_ClosesSilentTcpConnectionWithoutLeakingTasks()
    {
        var dir = Path.Combine(_tempDir, "ha13-handshake-timeout");
        using var storage = new ChunkStorage(dir, configuredCapacity: 10 * 1024 * 1024);
        var config = new DataServerConfig(
            "data", "ds-ha13-hs", 0, "127.0.0.1",
            new[] { "127.0.0.1:7000" }, dir, TokenKey);

        await using var host = new DataServerHost(
            config,
            storage,
            maxConcurrentConnections: 4,
            handshakeTimeout: TimeSpan.FromMilliseconds(250),
            idleReadTimeout: TimeSpan.FromSeconds(5));
        await host.StartAsync();

        using var silentClient = new TcpClient();
        await silentClient.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = silentClient.GetStream();

        // Sit silently without sending Hello; server should close connection after ~250ms
        var buf = new byte[16];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var bytesRead = await stream.ReadAsync(buf, readCts.Token);
        Assert.Equal(0, bytesRead);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (host.ActiveConnectionCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        Assert.Equal(0, host.ActiveConnectionCount);
    }

    [Fact]
    public async Task HA13_IdleReadTimeout_ClosesIdleConnectionAfterHandshakeWithoutLeakingTasks()
    {
        var dir = Path.Combine(_tempDir, "ha13-idle-timeout");
        using var storage = new ChunkStorage(dir, configuredCapacity: 10 * 1024 * 1024);
        var config = new DataServerConfig(
            "data", "ds-ha13-idle", 0, "127.0.0.1",
            new[] { "127.0.0.1:7000" }, dir, TokenKey);

        await using var host = new DataServerHost(
            config,
            storage,
            maxConcurrentConnections: 4,
            handshakeTimeout: TimeSpan.FromSeconds(5),
            idleReadTimeout: TimeSpan.FromMilliseconds(250));
        await host.StartAsync();

        using var idleClient = new TcpClient();
        await idleClient.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = idleClient.GetStream();

        var hello = new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client);
        await HandshakeHandler.ClientHandshakeAsync(stream, hello);

        // Sit idle after handshake; server should close connection after ~250ms
        var buf = new byte[16];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var bytesRead = await stream.ReadAsync(buf, readCts.Token);
        Assert.Equal(0, bytesRead);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (host.ActiveConnectionCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        Assert.Equal(0, host.ActiveConnectionCount);
    }

    private static long GetIndexFilesSize(string indexPath)
    {
        long total = 0;
        foreach (var path in new[] { indexPath, indexPath + "-wal", indexPath + "-shm" })
        {
            if (File.Exists(path))
            {
                total += new FileInfo(path).Length;
            }
        }
        return total;
    }
}
