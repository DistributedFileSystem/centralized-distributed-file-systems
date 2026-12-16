using System.Net.Sockets;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
using CommitUploadRequest = Dfs.Shared.Messages.CommitUpload;

namespace Dfs.Tests.Client;

public sealed class DfsClientTransferTests : IAsyncDisposable
{
    private const string TokenKey = "client-transfer-e2e-token-secret-12345";
    private readonly string _metaDir;
    private readonly string _dataDir;
    private readonly MetadataStore _store;
    private readonly MetadataServerConfig _metaConfig;
    private readonly ChunkStorage _storage;
    private readonly DataServerConfig _dataConfig;

    private MetadataServerHost? _metaHost;
    private DataServerHost? _dataHost;
    private DfsClient? _client;

    public DfsClientTransferTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _metaDir = Path.Combine(Path.GetTempPath(), $"dfs-meta-e2e-{id}");
        _dataDir = Path.Combine(Path.GetTempPath(), $"dfs-data-e2e-{id}");

        _metaConfig = new MetadataServerConfig(
            NodeRole: "metadata",
            NodeId: "meta-e2e",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: ["127.0.0.1:7000"],
            DataDir: _metaDir,
            TokenKey: TokenKey,
            AdminUser: "admin",
            AdminPassword: "admin-pass-123");

        _store = new MetadataStore(_metaConfig.OpLogPath, _metaConfig.DatabasePath);

        _storage = new ChunkStorage(_dataDir, configuredCapacity: 50L * 1024 * 1024 * 1024);
        _dataConfig = new DataServerConfig(
            NodeRole: "data",
            NodeId: "ds-e2e-1",
            ListenPort: 0,
            AdvertiseHost: "127.0.0.1",
            MetadataEndpoints: ["127.0.0.1:7000"],
            DataDir: _dataDir,
            TokenKey: TokenKey,
            CapacityBytes: 50L * 1024 * 1024 * 1024);
    }

    private async Task InitializeClusterAsync(
        int keepVersions = MetadataServerConfig.DefaultKeepVersions,
        int replicationFactor = 1,
        bool allowSameHostReplicas = false,
        string? tlsCertificatePath = null,
        string? tlsCaCertificatePath = null)
    {
        var config = _metaConfig with
        {
            KeepVersions = keepVersions,
            ReplicationFactor = replicationFactor,
            AllowSameHostReplicas = allowSameHostReplicas,
            TlsCertificatePath = tlsCertificatePath,
            TlsCaCertificatePath = tlsCaCertificatePath
        };
        _metaHost = new MetadataServerHost(config, _store);
        await _metaHost.StartAsync();

        _dataHost = new DataServerHost(_dataConfig with
        {
            TlsCertificatePath = tlsCertificatePath,
            TlsCaCertificatePath = tlsCaCertificatePath
        }, _storage);
        await _dataHost.StartAsync();

        // Register Data Server in Metadata Store with actual bound port
        var dataAddress = $"127.0.0.1:{_dataHost.BoundPort}";
        await _store.SubmitAsync(new RegisterDataServer(
            _dataConfig.NodeId,
            dataAddress,
            _dataConfig.CapacityBytes,
            40L * 1024 * 1024 * 1024,
            DateTime.UtcNow));

        var clientOptions = new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{_metaHost.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(10),
            TlsCaCertificatePath = tlsCaCertificatePath
        };

        _client = new DfsClient(clientOptions);
        await _client.LoginAsync(_metaConfig.AdminUser, _metaConfig.AdminPassword);
    }

    [Fact]
    public async Task UploadAndDownload_UseTlsForMetadataAndDataConnections()
    {
        var caPath = Path.Combine(_metaDir, "test-ca.cer");
        var certificatePath = Path.Combine(_metaDir, "test-server.pfx");
        Directory.CreateDirectory(_metaDir);

        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=DFS test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore.AddDays(1);
        using var ca = caRequest.CreateSelfSigned(notBefore, notAfter);

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=127.0.0.1", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(san.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var signed = serverRequest.Create(ca, notBefore,
            notAfter, RandomNumberGenerator.GetBytes(16));
        using var certificate = signed.CopyWithPrivateKey(serverKey);
        await File.WriteAllBytesAsync(caPath, ca.Export(X509ContentType.Cert));
        await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Pkcs12));

        await InitializeClusterAsync(replicationFactor: 3, allowSameHostReplicas: true,
            tlsCertificatePath: certificatePath, tlsCaCertificatePath: caPath);
        using var secondStorage = new ChunkStorage(Path.Combine(_dataDir, "tls-second"), configuredCapacity: 10L * 1024 * 1024);
        using var thirdStorage = new ChunkStorage(Path.Combine(_dataDir, "tls-third"), configuredCapacity: 10L * 1024 * 1024);
        var secureDataConfig = _dataConfig with { TlsCertificatePath = certificatePath, TlsCaCertificatePath = caPath };
        await using var second = new DataServerHost(secureDataConfig with { NodeId = "tls-ds-2" }, secondStorage);
        await using var third = new DataServerHost(secureDataConfig with { NodeId = "tls-ds-3" }, thirdStorage);
        await second.StartAsync();
        await third.StartAsync();
        await _store.SubmitAsync(new RegisterDataServer("tls-ds-2", $"127.0.0.1:{second.BoundPort}",
            _dataConfig.CapacityBytes, 30L * 1024 * 1024 * 1024, DateTime.UtcNow));
        await _store.SubmitAsync(new RegisterDataServer("tls-ds-3", $"127.0.0.1:{third.BoundPort}",
            _dataConfig.CapacityBytes, 20L * 1024 * 1024 * 1024, DateTime.UtcNow));
        var payload = "encrypted upload and download"u8.ToArray();
        var committed = await _client!.UploadFileAsync("/tls.txt", new MemoryStream(payload), 0);
        Assert.Equal(1, committed.Version);
        var chunk = Assert.Single(await _store.GetVersionChunksAsync(committed.Item.Id, committed.Version));
        Assert.Equal(3, chunk.Servers.Count);
        Assert.Equal(payload, (await secondStorage.ReadChunkAsync(chunk.ChunkId)).Data);
        Assert.Equal(payload, (await thirdStorage.ReadChunkAsync(chunk.ChunkId)).Data);
        using var destination = new MemoryStream();
        await _client.DownloadFileAsync("/tls.txt", destination);
        Assert.Equal(payload, destination.ToArray());

        using var otherKey = RSA.Create(2048);
        var otherRequest = new CertificateRequest("CN=Other CA", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        otherRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var otherCa = otherRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var wrongCaPath = Path.Combine(_metaDir, "wrong-ca.cer");
        await File.WriteAllBytesAsync(wrongCaPath, otherCa.Export(X509ContentType.Cert));
        using var untrustedClient = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{_metaHost!.BoundPort}"],
            TlsCaCertificatePath = wrongCaPath
        });
        var error = await Assert.ThrowsAsync<DfsException>(() =>
            untrustedClient.LoginAsync(_metaConfig.AdminUser, _metaConfig.AdminPassword));
        Assert.Equal(ErrorCode.Unavailable, error.Code);

        using var plaintextClient = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{_metaHost.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(2)
        });
        error = await Assert.ThrowsAsync<DfsException>(() =>
            plaintextClient.LoginAsync(_metaConfig.AdminUser, _metaConfig.AdminPassword));
        Assert.Equal(ErrorCode.Unavailable, error.Code);
    }

    [Fact]
    public async Task ReplicatedFile_DownloadFallsBackWhenFirstReplicaIsCorruptOrOffline()
    {
        await InitializeClusterAsync(replicationFactor: 3, allowSameHostReplicas: true);
        Assert.NotNull(_client);

        using var secondStorage = new ChunkStorage(Path.Combine(_dataDir, "second"), configuredCapacity: 10L * 1024 * 1024);
        using var thirdStorage = new ChunkStorage(Path.Combine(_dataDir, "third"), configuredCapacity: 10L * 1024 * 1024);
        await using var second = new DataServerHost(_dataConfig with { NodeId = "ds-e2e-2" }, secondStorage);
        await using var third = new DataServerHost(_dataConfig with { NodeId = "ds-e2e-3" }, thirdStorage);
        await second.StartAsync();
        await third.StartAsync();
        await _store.SubmitAsync(new RegisterDataServer("ds-e2e-2", $"127.0.0.1:{second.BoundPort}",
            _dataConfig.CapacityBytes, 30L * 1024 * 1024 * 1024, DateTime.UtcNow));
        await _store.SubmitAsync(new RegisterDataServer("ds-e2e-3", $"127.0.0.1:{third.BoundPort}",
            _dataConfig.CapacityBytes, 20L * 1024 * 1024 * 1024, DateTime.UtcNow));

        var payload = "client writes once to the first replica"u8.ToArray();
        using var source = new MemoryStream(payload);
        var committed = await _client.UploadFileAsync("/replicated.txt", source, 0);
        Assert.Equal(1, committed.Version);
        var chunks = await _store.GetVersionChunksAsync(committed.Item.Id, committed.Version);
        var chunk = Assert.Single(chunks);
        Assert.Equal(3, chunk.Servers.Count);
        Assert.Equal(payload, (await _storage.ReadChunkAsync(chunk.ChunkId)).Data);
        Assert.Equal(payload, (await secondStorage.ReadChunkAsync(chunk.ChunkId)).Data);
        Assert.Equal(payload, (await thirdStorage.ReadChunkAsync(chunk.ChunkId)).Data);

        // Metadata returns replica locations ordered by address, so the first port
        // varies between test runs. Damage the replica the client will read first.
        var firstAddress = chunk.Servers[0];
        var primaryAddress = $"127.0.0.1:{_dataHost!.BoundPort}";
        var secondAddress = $"127.0.0.1:{second.BoundPort}";
        var thirdAddress = $"127.0.0.1:{third.BoundPort}";
        Assert.Contains(firstAddress, new[] { primaryAddress, secondAddress, thirdAddress });
        var firstStorage = firstAddress == primaryAddress ? _storage :
            firstAddress == secondAddress ? secondStorage : thirdStorage;
        var firstHost = firstAddress == primaryAddress ? _dataHost :
            firstAddress == secondAddress ? second : third;
        var firstNodeId = firstAddress == primaryAddress ? _dataConfig.NodeId :
            firstAddress == secondAddress ? "ds-e2e-2" : "ds-e2e-3";

        await firstStorage.WriteChunkAsync(chunk.ChunkId, "damaged replica"u8.ToArray());
        using var afterCorruption = new MemoryStream();
        await _client.DownloadFileAsync("/replicated.txt", afterCorruption);
        Assert.Equal(payload, afterCorruption.ToArray());
        var reports = await _store.ListAuditAsync(null, null, null, 100);
        Assert.Contains(reports, entry => entry.Action == nameof(MessageType.ReportBadReplica) &&
            entry.Target == $"{chunk.ChunkId}@{firstAddress}:ChecksumMismatch");


        // Stop both the first and second ordered replicas (leaving the third healthy) so that
        // regardless of whether HA-04/HA-09 self-healing has already restored firstAddress,
        // the client must hit an offline replica first, report Unavailable, and fall back to the third replica.
        var secondInOrderAddress = chunk.Servers[1];
        var secondInOrderHost = secondInOrderAddress == primaryAddress ? _dataHost :
            secondInOrderAddress == secondAddress ? second : third;
        var secondInOrderNodeId = secondInOrderAddress == primaryAddress ? _dataConfig.NodeId :
            secondInOrderAddress == secondAddress ? "ds-e2e-2" : "ds-e2e-3";

        await firstHost.StopAsync();
        await secondInOrderHost.StopAsync();
        await _store.SubmitAsync(new UpdateHeartbeat(firstNodeId, 30L * 1024 * 1024 * 1024, 1,
            DateTime.UtcNow.AddMinutes(1)));
        await _store.SubmitAsync(new UpdateHeartbeat(secondInOrderNodeId, 30L * 1024 * 1024 * 1024, 1,
            DateTime.UtcNow.AddMinutes(1)));
        using var afterFailure = new MemoryStream();
        await _client.DownloadFileAsync("/replicated.txt", afterFailure);
        Assert.Equal(payload, afterFailure.ToArray());
        reports = await _store.ListAuditAsync(null, null, null, 100);
        Assert.Contains(reports, entry => entry.Action == nameof(MessageType.ReportBadReplica) &&
            (entry.Target == $"{chunk.ChunkId}@{firstAddress}:Unavailable" ||
             entry.Target == $"{chunk.ChunkId}@{secondInOrderAddress}:Unavailable"));
    }

    [Fact]
    public async Task UploadFileAsync_WhenPipelineBreaks_ReplansWithLeaderAndCommitsNewLocations()
    {
        await InitializeClusterAsync(replicationFactor: 3, allowSameHostReplicas: true);
        Assert.NotNull(_client);

        using var secondStorage = new ChunkStorage(Path.Combine(_dataDir, "recovery-second"), configuredCapacity: 10L * 1024 * 1024);
        using var thirdStorage = new ChunkStorage(Path.Combine(_dataDir, "recovery-third"), configuredCapacity: 10L * 1024 * 1024);
        await using var second = new DataServerHost(_dataConfig with { NodeId = "ds-recovery-2" }, secondStorage);
        await using var third = new DataServerHost(_dataConfig with { NodeId = "ds-recovery-3" }, thirdStorage);
        await second.StartAsync();
        await third.StartAsync();

        var futureHeartbeat = DateTime.UtcNow.AddMinutes(1);
        await _store.SubmitAsync(new UpdateHeartbeat(_dataConfig.NodeId, 40L * 1024 * 1024 * 1024, 0, futureHeartbeat));
        await _store.SubmitAsync(new RegisterDataServer("ds-recovery-2", $"127.0.0.1:{second.BoundPort}",
            _dataConfig.CapacityBytes, 30L * 1024 * 1024 * 1024, futureHeartbeat));
        await _store.SubmitAsync(new RegisterDataServer("ds-recovery-3", $"127.0.0.1:{third.BoundPort}",
            _dataConfig.CapacityBytes, 20L * 1024 * 1024 * 1024, futureHeartbeat));

        var failedListener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        failedListener.Start();
        try
        {
            var failedPort = ((System.Net.IPEndPoint)failedListener.LocalEndpoint).Port;
            var failedAddress = $"127.0.0.1:{failedPort}";
            await _store.SubmitAsync(new RegisterDataServer("ds-broken", failedAddress,
                50L * 1024 * 1024 * 1024, 35L * 1024 * 1024 * 1024, DateTime.UtcNow));

            var payload = "retry the chunk with a fresh placement"u8.ToArray();
            using var source = new MemoryStream(payload);
            var uploadTask = _client.UploadFileAsync("/recovered.txt", source, 0);
            using var failedConnection = await failedListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, _store.MarkDeadServers(DateTime.UtcNow.AddSeconds(1)));
            failedConnection.Dispose();

            var committed = await uploadTask;
            var chunk = Assert.Single(await _store.GetVersionChunksAsync(committed.Item.Id, committed.Version));
            Assert.Equal(3, chunk.Servers.Count);
            Assert.DoesNotContain(failedAddress, chunk.Servers);
            Assert.Equal(payload, (await _storage.ReadChunkAsync(chunk.ChunkId)).Data);
            Assert.Equal(payload, (await secondStorage.ReadChunkAsync(chunk.ChunkId)).Data);
            Assert.Equal(payload, (await thirdStorage.ReadChunkAsync(chunk.ChunkId)).Data);
        }
        finally
        {
            failedListener.Stop();
        }
    }

    [Fact]
    public async Task MultiChunkUpload_And_Download_PreservesContentAndChecksums()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        // Create 5 MB of random payload (> 4 MB chunk size -> 2 chunks)
        var payloadSize = 5 * 1024 * 1024;
        var originalBytes = RandomNumberGenerator.GetBytes(payloadSize);
        var originalSha = Convert.ToHexStringLower(SHA256.HashData(originalBytes));

        var uploadReports = new List<(long Transferred, long Total)>();
        var uploadProgress = new SynchronousProgress<(long Transferred, long Total)>(uploadReports.Add);

        // Upload
        using var uploadStream = new MemoryStream(originalBytes);
        var commitRes = await _client.UploadFileAsync("/test-5mb.bin", uploadStream, 0, uploadProgress);

        Assert.NotNull(commitRes);
        Assert.Equal(1, commitRes.Version);
        Assert.Equal(payloadSize, commitRes.Item.Size);
        Assert.NotEmpty(uploadReports);
        Assert.Equal((payloadSize, payloadSize), uploadReports[^1]);

        // Download with progress
        var downloadReports = new List<(long Transferred, long Total)>();
        var downloadProgress = new SynchronousProgress<(long Transferred, long Total)>(downloadReports.Add);

        using var downloadStream = new MemoryStream();
        await _client.DownloadFileAsync("/test-5mb.bin", downloadStream, version: 0, progress: downloadProgress);

        var downloadedBytes = downloadStream.ToArray();
        Assert.Equal(payloadSize, downloadedBytes.Length);
        Assert.Equal(originalBytes, downloadedBytes);
        Assert.NotEmpty(downloadReports);
        Assert.Equal((payloadSize, payloadSize), downloadReports[^1]);

        var downloadedSha = Convert.ToHexStringLower(SHA256.HashData(downloadedBytes));
        Assert.Equal(originalSha, downloadedSha);
        var audit = await _client.ListAuditAsync();
        Assert.Contains(audit, entry => entry.Action == nameof(MessageType.CommitUpload) && entry.Allowed);
    }

    [Fact]
    public async Task UploadFileAsync_MemoryStreamWithNonZeroPosition_UploadsOnlyRemainingBytes()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        var buffer = new byte[100];
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)(i + 1);

        using var stream = new MemoryStream(buffer);
        stream.Position = 40; // 60 bytes remain from 40 to 99

        var commitRes = await _client.UploadFileAsync("/offset.txt", stream, 0);
        Assert.Equal(1, commitRes.Version);
        Assert.Equal(60, commitRes.Item.Size);

        using var downloadStream = new MemoryStream();
        await _client.DownloadFileAsync("/offset.txt", downloadStream);

        var downloaded = downloadStream.ToArray();
        Assert.Equal(60, downloaded.Length);
        Assert.Equal(buffer[40..], downloaded);
    }

    [Fact]
    public async Task UploadFileAsync_AbortsUploadOnServer_WhenChunkUploadFails()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        // Register a fake non-existent data server with enormous capacity so chunks are routed there
        await _store.SubmitAsync(new RegisterDataServer(
            "ds-unreachable",
            "127.0.0.1:19999",
            100L * 1024 * 1024 * 1024,
            100L * 1024 * 1024 * 1024,
            DateTime.UtcNow));

        var bytes = new byte[50];
        using var stream = new MemoryStream(bytes);

        // Upload should fail because chunk cannot be written to unreachable data server
        await Assert.ThrowsAsync<DfsException>(() =>
            _client.UploadFileAsync("/failing-upload.bin", stream, 0));

        // Verify that in-flight uploads on metadata store have been cleaned up via AbortUpload
        // No upload record should remain for /failing-upload.bin
        var item = await _store.FindItemByPathAsync("/failing-upload.bin");
        Assert.Null(item);
    }

    [Fact]
    public async Task UploadFileAsync_WhenDataServerClosesWithoutWriteResponse_ReturnsUnavailable()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fakeDataServer = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = accepted.GetStream();
                await HandshakeHandler.ServerHandshakeAsync(stream, "fake-data-server", NodeType.Data, timeout.Token);
                var write = await FrameCodec.ReadRawFrameAsync(stream, timeout.Token);
                Assert.Equal(MessageType.WriteChunk, write?.Type);
            });

            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            await _store.SubmitAsync(new RegisterDataServer("ds-eof", $"127.0.0.1:{port}",
                100L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, DateTime.UtcNow));

            using var source = new MemoryStream("content"u8.ToArray());
            var ex = await Assert.ThrowsAsync<DfsException>(() => _client.UploadFileAsync("/eof.txt", source, 0));
            Assert.Equal(ErrorCode.Unavailable, ex.Code);
            await fakeDataServer;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task StaleBaseVersion_ThrowsConflict_AndNewVersionSucceeds()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        var contentV1 = "Version 1 file content"u8.ToArray();
        using var stream1 = new MemoryStream(contentV1);
        var res1 = await _client.UploadFileAsync("/versioned.txt", stream1, 0);
        Assert.Equal(1, res1.Version);

        // Uploading again with baseVersion = 0 must fail with Conflict
        var contentV2 = "Version 2 new file content"u8.ToArray();
        using var stream2Stale = new MemoryStream(contentV2);
        var ex = await Assert.ThrowsAsync<DfsException>(() =>
            _client.UploadFileAsync("/versioned.txt", stream2Stale, 0));
        Assert.Equal(ErrorCode.Conflict, ex.Code);

        // Uploading with baseVersion = 1 must succeed and produce version 2
        using var stream2Valid = new MemoryStream(contentV2);
        var res2 = await _client.UploadFileAsync("/versioned.txt", stream2Valid, 1);
        Assert.Equal(2, res2.Version);

        // Download version 1
        using var streamV1 = new MemoryStream();
        await _client.DownloadFileAsync("/versioned.txt", streamV1, version: 1);
        Assert.Equal(contentV1, streamV1.ToArray());

        // Download version 2
        using var streamV2 = new MemoryStream();
        await _client.DownloadFileAsync("/versioned.txt", streamV2, version: 2);
        Assert.Equal(contentV2, streamV2.ToArray());
    }

    [Fact]
    public async Task EmptyFile_UploadAndDownload_WorksCleanly()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        var emptyBytes = Array.Empty<byte>();
        using var uploadStream = new MemoryStream(emptyBytes);
        var commitRes = await _client.UploadFileAsync("/empty.txt", uploadStream, 0);

        Assert.Equal(1, commitRes.Version);
        Assert.Equal(0, commitRes.Item.Size);

        using var downloadStream = new MemoryStream();
        await _client.DownloadFileAsync("/empty.txt", downloadStream);

        Assert.Empty(downloadStream.ToArray());
    }

    [Fact]
    public async Task VersionHistory_ListVersions_DownloadSpecificVersion_AndKeepVersionsPruning()
    {
        await InitializeClusterAsync(keepVersions: 2);
        Assert.NotNull(_client);

        var payloads = new[]
        {
            "content v1"u8.ToArray(),
            "content v2 longer"u8.ToArray(),
            "content v3 even longer"u8.ToArray(),
            "content v4 final"u8.ToArray()
        };

        for (var i = 0; i < payloads.Length; i++)
        {
            using var ms = new MemoryStream(payloads[i]);
            var res = await _client.UploadFileAsync("/history.txt", ms, baseVersion: i);
            Assert.Equal(i + 1, res.Version);
        }

        var versions = await _client.ListVersionsAsync("/history.txt");
        Assert.Equal([4, 3], versions.Select(v => v.Version));
        Assert.Equal([payloads[3].Length, payloads[2].Length], versions.Select(v => v.Size));

        // Retained version 3 and latest (version 0 -> 4) can still be downloaded
        using var dlV3 = new MemoryStream();
        await _client.DownloadFileAsync("/history.txt", dlV3, version: 3);
        Assert.Equal(payloads[2], dlV3.ToArray());

        using var dlLatest = new MemoryStream();
        await _client.DownloadFileAsync("/history.txt", dlLatest, version: 0);
        Assert.Equal(payloads[3], dlLatest.ToArray());

        // Pruned versions 1 and 2 and non-existent version 5 throw NotFound
        foreach (var missingVersion in new[] { 1, 2, 5 })
        {
            using var dlMissing = new MemoryStream();
            var ex = await Assert.ThrowsAsync<DfsException>(() =>
                _client.DownloadFileAsync("/history.txt", dlMissing, version: missingVersion));
            Assert.Equal(ErrorCode.NotFound, ex.Code);
        }
    }

    [Fact]
    public async Task CommitUpload_MidFlightVersionConflict_ThrowsConflictWithDetails()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        await _client.UploadFileAsync("/race.txt", new MemoryStream("v1"u8.ToArray()), baseVersion: 0);

        // User starts upload based on version 1 over raw TCP
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _metaHost!.BoundPort);
        await using var stream = tcp.GetStream();
        await HandshakeHandler.ClientHandshakeAsync(stream, new Hello(Guid.NewGuid().ToString("D"), ProtocolConstants.CurrentProtocolVersion, NodeType.Client));

        await FrameCodec.WriteMessageAsync(stream, MessageType.Login, new Login(Guid.NewGuid().ToString("D"), _metaConfig.AdminUser, _metaConfig.AdminPassword));
        var loginRes = await FrameCodec.ReadMessageAsync<LoginResponse>(stream, MessageType.LoginResponse);
        Assert.NotNull(loginRes);

        var staleBytes = Encoding.UTF8.GetBytes("stale v2");
        await FrameCodec.WriteMessageAsync(stream, MessageType.CreateUpload, new CreateUpload(Guid.NewGuid().ToString("D"), loginRes.Session, "/race.txt", staleBytes.Length, BaseVersion: 1));
        var createRes = await FrameCodec.ReadMessageAsync<CreateUploadResponse>(stream, MessageType.CreateUploadResponse);
        Assert.NotNull(createRes);

        // Concurrent writer commits version 2 before the first upload commits
        var winner = await _client.UploadFileAsync("/race.txt", new MemoryStream("winner v2"u8.ToArray()), baseVersion: 1);
        Assert.Equal(2, winner.Version);

        // Attempting to commit the in-flight upload must return Conflict with currentVersion = 2
        var sha = Convert.ToHexStringLower(SHA256.HashData(staleBytes));
        var checksums = new ValueList<ChecksumInfo>([new ChecksumInfo(createRes.Chunks[0].ChunkId, staleBytes.Length, sha)]);
        await FrameCodec.WriteMessageAsync(stream, MessageType.CommitUpload, new CommitUploadRequest(Guid.NewGuid().ToString("D"), loginRes.Session, createRes.UploadId, checksums));
        var frame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(frame);
        Assert.Equal(MessageType.Error, frame.Type);

        var err = FrameSerialization.DeserializeJson<ErrorResponse>(frame.Payload);
        Assert.Equal(ErrorCode.Conflict, err.Code);
        Assert.NotNull(err.Details);
        Assert.True(err.Details.TryGetValue("currentVersion", out var currentVerElem));
        Assert.Equal(2, currentVerElem.GetInt32());
    }

    [Fact]
    public async Task UploadFileAsync_AbortsUpload_WhenCommitUploadFailsWithConflict()
    {
        await InitializeClusterAsync();
        Assert.NotNull(_client);

        // Concurrent new-file race: while client 1 uploads chunks for /abort-on-conflict.txt (baseVersion 0),
        // client 2 creates the file first, causing client 1's CommitUpload to fail with Conflict.
        using var client2 = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{_metaHost!.BoundPort}"],
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(10)
        });
        await client2.LoginAsync(_metaConfig.AdminUser, _metaConfig.AdminPassword);

        var raced = false;
        var progress = new SyncProgress<(long BytesTransferred, long TotalBytes)>(_ =>
        {
            if (raced) return;
            raced = true;
            client2.UploadFileAsync("/abort-on-conflict.txt", new MemoryStream("winner"u8.ToArray()), baseVersion: 0)
                .GetAwaiter().GetResult();
        });

        var ex = await Assert.ThrowsAsync<DfsException>(() =>
            _client.UploadFileAsync("/abort-on-conflict.txt", new MemoryStream("loser"u8.ToArray()), baseVersion: 0, progress));
        Assert.Equal(ErrorCode.Conflict, ex.Code);

        // Verify no orphan upload record remains in SQLite
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = _metaConfig.DatabasePath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM uploads";
        var count = Convert.ToInt64(cmd.ExecuteScalar());
        Assert.Equal(0L, count);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }
        if (_metaHost is not null)
        {
            await _metaHost.DisposeAsync();
        }
        if (_dataHost is not null)
        {
            await _dataHost.DisposeAsync();
        }
        _store.Dispose();
        _storage.Dispose();

        try
        {
            if (Directory.Exists(_metaDir)) Directory.Delete(_metaDir, true);
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, true);
        }
        catch
        {
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
