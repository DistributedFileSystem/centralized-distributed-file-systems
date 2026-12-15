using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Dfs.Client.Core;
using Dfs.Consensus;
using Dfs.Fakes;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;

namespace Dfs.Tests.Metadata;

[Collection("RaftCluster")]
public sealed class ReplicationStatusTests : IAsyncDisposable
{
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
    public async Task ReplicationStatus_AllReplicasAliveOnDistinctHosts_ReturnsHealthy()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 3, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.12:7001", now);
        await RegisterServerAsync(host.Store, "ds-3", "192.168.10.13:7001", now);

        var file = await SeedCommittedFileAsync(host.Store, "/healthy.bin",
            [("c-1", 1024, ["ds-1", "ds-2", "ds-3"])]);

        var status = await admin.GetReplicationStatusAsync(file.Id);

        Assert.Equal(file.Id, status.Item.Id);
        Assert.Equal(1, status.Version);
        Assert.Equal(3, status.ReplicationFactor);
        Assert.False(status.AllowSameHostReplicas);
        Assert.Equal(ReplicationHealth.Healthy, status.Status);
        Assert.Equal(1, status.HealthyChunks);
        Assert.Equal(0, status.UnderReplicatedChunks);
        Assert.Equal(0, status.UnavailableChunks);
        Assert.Equal(0, status.OverReplicatedChunks);

        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.Healthy, chunk.Status);
        Assert.Equal(3, chunk.TotalReplicas);
        Assert.Equal(3, chunk.AliveReplicas);
        Assert.Equal(3, chunk.DistinctAliveHosts);
        Assert.True(chunk.PlacementSatisfied);
        Assert.All(chunk.Replicas, r =>
        {
            Assert.True(r.ServerRegistered);
            Assert.Equal(DataServerStatus.Alive, r.Status);
            Assert.False(string.IsNullOrEmpty(r.Host));
            Assert.False(string.IsNullOrEmpty(r.PlacementDomain));
        });
    }

    [Fact]
    public async Task ReplicationStatus_FewerAliveReplicasThanTarget_RetainsDeadReplicasAndReturnsUnderReplicated()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 3, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.12:7001", now);
        await RegisterServerAsync(host.Store, "ds-3", "192.168.10.13:7001", now);

        var file = await SeedCommittedFileAsync(host.Store, "/degraded.bin",
            [("c-1", 512, ["ds-1", "ds-2", "ds-3"])]);

        // Simulate ds-3 timing out (Dead)
        Assert.Equal(0, ((MetadataStore)host.Store).MarkDeadServers(now.AddSeconds(-1)));
        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now.AddSeconds(20));
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.12:7001", now.AddSeconds(20));
        Assert.Equal(1, ((MetadataStore)host.Store).MarkDeadServers(now.AddSeconds(10)));

        var status = await admin.GetReplicationStatusAsync(file.Id, 1);

        Assert.Equal(ReplicationHealth.UnderReplicated, status.Status);
        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.UnderReplicated, chunk.Status);
        Assert.Equal(3, chunk.TotalReplicas);
        Assert.Equal(2, chunk.AliveReplicas);
        Assert.Equal(2, chunk.DistinctAliveHosts);
        Assert.False(chunk.PlacementSatisfied);
        Assert.Contains(chunk.Replicas, r => r.NodeId == "ds-3" && r.Status == DataServerStatus.Dead && r.ServerRegistered);
        Assert.Equal(2, chunk.Replicas.Count(r => r.Status == DataServerStatus.Alive));
    }

    [Fact]
    public async Task ReplicationStatus_ZeroAliveReplicas_ReturnsUnavailable()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 3, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        var file = await SeedCommittedFileAsync(host.Store, "/offline.bin",
            [("c-1", 256, ["ds-1"])]);

        Assert.Equal(1, ((MetadataStore)host.Store).MarkDeadServers(now.AddSeconds(30)));

        var status = await admin.GetReplicationStatusAsync(file.Id);
        Assert.Equal(ReplicationHealth.Unavailable, status.Status);
        Assert.Equal(1, status.UnavailableChunks);
        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.Unavailable, chunk.Status);
        Assert.Equal(1, chunk.TotalReplicas);
        Assert.Equal(0, chunk.AliveReplicas);
        Assert.False(chunk.PlacementSatisfied);
        Assert.Equal(DataServerStatus.Dead, Assert.Single(chunk.Replicas).Status);
    }

    [Fact]
    public async Task ReplicationStatus_MoreAliveReplicasThanTarget_ReturnsOverReplicated()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 3, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.12:7001", now);
        await RegisterServerAsync(host.Store, "ds-3", "192.168.10.13:7001", now);
        await RegisterServerAsync(host.Store, "ds-4", "192.168.10.14:7001", now);

        var file = await SeedCommittedFileAsync(host.Store, "/over.bin",
            [("c-1", 256, ["ds-1", "ds-2", "ds-3", "ds-4"])]);

        var status = await admin.GetReplicationStatusAsync(file.Id);
        Assert.Equal(ReplicationHealth.OverReplicated, status.Status);
        Assert.Equal(1, status.OverReplicatedChunks);
        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.OverReplicated, chunk.Status);
        Assert.Equal(4, chunk.TotalReplicas);
        Assert.Equal(4, chunk.AliveReplicas);
        Assert.Equal(4, chunk.DistinctAliveHosts);
        Assert.True(chunk.PlacementSatisfied);
    }

    [Fact]
    public async Task ReplicationStatus_SameHostReplicas_IsUnderReplicatedWhenDistinctHostsRequired()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 3, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        // Three Alive nodes, but ds-1 and ds-2 share the same host (192.168.10.11)
        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.11:7002", now);
        await RegisterServerAsync(host.Store, "ds-3", "192.168.10.12:7001", now);

        var file = await SeedCommittedFileAsync(host.Store, "/samehost.bin",
            [("c-1", 512, ["ds-1", "ds-2", "ds-3"])]);

        var status = await admin.GetReplicationStatusAsync(file.Id);
        Assert.Equal(ReplicationHealth.UnderReplicated, status.Status);
        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.UnderReplicated, chunk.Status);
        Assert.Equal(3, chunk.AliveReplicas);
        Assert.Equal(2, chunk.DistinctAliveHosts);
        Assert.False(chunk.PlacementSatisfied);
    }

    [Fact]
    public async Task ReplicationStatus_MixedChunksAndUnregisteredOrEmptyChunk_AggregatesWorstStatus()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 2, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.12:7001", now);
        await RegisterServerAsync(host.Store, "ds-3", "192.168.10.13:7001", now);

        // Chunk 0: 2 Alive (Healthy), Chunk 1: 3 Alive (OverReplicated), Chunk 2: 0 locations (Unavailable)
        var mixedFile = await SeedCommittedFileAsync(host.Store, "/mixed.bin",
        [
            ("c-0", 100, ["ds-1", "ds-2"]),
            ("c-1", 100, ["ds-1", "ds-2", "ds-3"]),
            ("c-2", 100, Array.Empty<string>()),
        ]);

        // Capture audit count to assert read-only query does not mutate store or audit log
        var auditBefore = (await host.Store.ListAuditAsync(null, null, null, 200)).Count;

        var status = await admin.GetReplicationStatusAsync(mixedFile.Id);

        Assert.Equal(ReplicationHealth.Unavailable, status.Status);
        Assert.Equal(1, status.HealthyChunks);
        Assert.Equal(0, status.UnderReplicatedChunks);
        Assert.Equal(1, status.UnavailableChunks);
        Assert.Equal(1, status.OverReplicatedChunks);
        Assert.Equal(3, status.Chunks.Count);
        Assert.Empty(status.Chunks[2].Replicas);

        var auditAfter = (await host.Store.ListAuditAsync(null, null, null, 200)).Count;
        Assert.Equal(auditBefore, auditAfter);

        // Missing server row in data_servers while chunk_locations references ds-missing
        using var conn = OpenRawDb(host.Config.DatabasePath);
        using (var pragmaOff = conn.CreateCommand())
        {
            pragmaOff.CommandText = "PRAGMA foreign_keys = OFF; INSERT INTO chunk_locations (chunk_id, server_id) VALUES ('c-0', 'ds-missing');";
            pragmaOff.ExecuteNonQuery();
        }
        var withOrphan = await admin.GetReplicationStatusAsync(mixedFile.Id);
        var orphanReplica = Assert.Single(withOrphan.Chunks[0].Replicas, r => r.NodeId == "ds-missing");
        Assert.False(orphanReplica.ServerRegistered);
        Assert.Null(orphanReplica.Address);
        Assert.Null(orphanReplica.Status);
    }

    [Fact]
    public async Task ReplicationStatus_MissingFileVersionFolderOrUnauthorized_ReturnsExpectedErrors()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 1, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;
        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);

        var file = await SeedCommittedFileAsync(host.Store, "/secret.bin", [("c-1", 64, ["ds-1"])]);
        var folder = await admin.CreateFolderAsync("/docs");
        var credRes = await new UserCredentialService(host.Store).CreateUserAsync(
            "u-bob", "bob", "BobPass1!", DateTime.UtcNow);
        Assert.True(credRes.Success, credRes.Message);
        var bob = await LoginAsync(host, "bob", "BobPass1!");

        Assert.Equal(ErrorCode.NotFound,
            (await Assert.ThrowsAsync<DfsException>(() => admin.GetReplicationStatusAsync("i-missing"))).Code);
        Assert.Equal(ErrorCode.NotFound,
            (await Assert.ThrowsAsync<DfsException>(() => admin.GetReplicationStatusAsync(file.Id, 99))).Code);
        Assert.Equal(ErrorCode.BadRequest,
            (await Assert.ThrowsAsync<DfsException>(() => admin.GetReplicationStatusAsync(folder.Id))).Code);

        var forbiddenEx = await Assert.ThrowsAsync<DfsException>(() => bob.GetReplicationStatusAsync(file.Id));
        Assert.Equal(ErrorCode.Forbidden, forbiddenEx.Code);

        // Empty file has 0 chunks and reports Healthy
        var emptyFile = await SeedCommittedFileAsync(host.Store, "/empty.bin", []);
        var emptyStatus = await admin.GetReplicationStatusAsync(emptyFile.Id);
        Assert.Equal(ReplicationHealth.Healthy, emptyStatus.Status);
        Assert.Empty(emptyStatus.Chunks);
    }

    [Fact]
    public async Task ReplicationStatus_FollowsNotLeaderRedirectOverTcp()
    {
        var now = DateTime.UtcNow;
        var (leader, _) = await StartServerAsync(replicationFactor: 1, allowSameHostReplicas: false);
        await RegisterServerAsync(leader.Store, "ds-1", "192.168.10.11:7001", now);
        var file = await SeedCommittedFileAsync(leader.Store, "/ha.bin", [("c-1", 128, ["ds-1"])]);

        var followerDir = CreateTempDir();
        var followerConfig = new MetadataServerConfig(
            NodeRole: "metadata", NodeId: "meta-follower", ListenPort: 0,
            AdvertiseHost: "127.0.0.1", MetadataEndpoints: [$"127.0.0.1:{leader.BoundPort}"],
            DataDir: followerDir, TokenKey: "0123456789abcdef0123456789abcdef",
            AdminUser: "admin", AdminPassword: "AdminPassword123!");
        var followerStore = new RedirectOnReplicationReadStore(
            leader.Store, $"127.0.0.1:{leader.BoundPort}");
        var follower = new MetadataServerHost(followerConfig, followerStore);
        _disposables.Add(follower);
        await follower.StartAsync();

        var client = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [$"127.0.0.1:{follower.BoundPort}"]
        });
        _disposables.Add(client);

        await client.LoginAsync("admin", "AdminPassword123!");
        Assert.Equal($"127.0.0.1:{follower.BoundPort}", client.ConnectedEndpoint);

        // Follower now rejects ReplicationStatus reads with NotLeader + leader hint
        followerStore.RedirectReplicationStatus = true;

        var status = await client.GetReplicationStatusAsync(file.Id);
        Assert.Equal(ReplicationHealth.Healthy, status.Status);
        Assert.Equal($"127.0.0.1:{leader.BoundPort}", client.ConnectedEndpoint);
    }

    [Fact]
    public async Task FakeDfsClient_ReturnsReplicationStatus()
    {
        var fake = new FakeDfsClient();
        await fake.LoginAsync("demo", "demo");

        var status = await fake.GetReplicationStatusAsync("i-readme");
        Assert.Equal(ReplicationHealth.Healthy, status.Status);
        Assert.Equal(3, status.ReplicationFactor);
        Assert.Single(status.Chunks);
        Assert.Equal(3, status.Chunks[0].AliveReplicas);
    }

    [Fact]
    public async Task ReplicationStatus_SameHostDifferentPorts_IsHealthyWhenAllowSameHostEnabled()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 2, allowSameHostReplicas: true);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.11:7002", now);

        var file = await SeedCommittedFileAsync(host.Store, "/samehost-allowed.bin",
            [("c-1", 512, ["ds-1", "ds-2"])]);

        var status = await admin.GetReplicationStatusAsync(file.Id);

        Assert.True(status.AllowSameHostReplicas);
        Assert.Equal(ReplicationHealth.Healthy, status.Status);
        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.Healthy, chunk.Status);
        Assert.Equal(2, chunk.AliveReplicas);
        Assert.Equal(1, chunk.DistinctAliveHosts);
        Assert.True(chunk.PlacementSatisfied);
        Assert.Contains(chunk.Replicas, r => r.NodeId == "ds-1" && r.PlacementDomain == "192.168.10.11:7001");
        Assert.Contains(chunk.Replicas, r => r.NodeId == "ds-2" && r.PlacementDomain == "192.168.10.11:7002");
    }

    [Fact]
    public async Task ReplicationStatus_MoreAliveReplicasThanFactorOnFewerHosts_ReturnsUnderReplicated()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 3, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        // 4 ALIVE nodes, but only 2 distinct hosts (192.168.10.11 and 192.168.10.12)
        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.11:7002", now);
        await RegisterServerAsync(host.Store, "ds-3", "192.168.10.12:7001", now);
        await RegisterServerAsync(host.Store, "ds-4", "192.168.10.12:7002", now);

        var file = await SeedCommittedFileAsync(host.Store, "/four-on-two-hosts.bin",
            [("c-1", 256, ["ds-1", "ds-2", "ds-3", "ds-4"])]);

        var status = await admin.GetReplicationStatusAsync(file.Id);

        Assert.Equal(ReplicationHealth.UnderReplicated, status.Status);
        Assert.Equal(1, status.UnderReplicatedChunks);
        Assert.Equal(0, status.OverReplicatedChunks);
        var chunk = Assert.Single(status.Chunks);
        Assert.Equal(ReplicationHealth.UnderReplicated, chunk.Status);
        Assert.Equal(4, chunk.AliveReplicas);
        Assert.Equal(2, chunk.DistinctAliveHosts);
        Assert.False(chunk.PlacementSatisfied);
    }

    [Fact]
    public async Task ReplicationStatus_MultiVersionFile_ReturnsRequestedVersionOrCurrentWhenZero()
    {
        var (host, admin) = await StartServerAsync(replicationFactor: 2, allowSameHostReplicas: false);
        var now = DateTime.UtcNow;

        await RegisterServerAsync(host.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(host.Store, "ds-2", "192.168.10.12:7001", now);

        var file = await SeedCommittedFileAsync(host.Store, "/versioned.bin",
            [("c-v1", 128, ["ds-1", "ds-2"])]);
        await SeedNewVersionAsync(host.Store, file, baseVersion: 1,
            [("c-v2", 256, ["ds-1"])]);

        var currentStatus = await admin.GetReplicationStatusAsync(file.Id, 0);
        Assert.Equal(2, currentStatus.Version);
        Assert.Equal(ReplicationHealth.UnderReplicated, currentStatus.Status);
        Assert.Equal("c-v2", Assert.Single(currentStatus.Chunks).ChunkId);

        var v1Status = await admin.GetReplicationStatusAsync(file.Id, 1);
        Assert.Equal(1, v1Status.Version);
        Assert.Equal(ReplicationHealth.Healthy, v1Status.Status);
        Assert.Equal("c-v1", Assert.Single(v1Status.Chunks).ChunkId);
    }

    [Fact]
    public async Task ReplicationStatus_EmptyFileIdOrNegativeVersion_ReturnsBadRequestOverTcp()
    {
        var (host, _) = await StartServerAsync(replicationFactor: 1, allowSameHostReplicas: false);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", host.BoundPort);
        await using var stream = tcp.GetStream();

        await FrameCodec.WriteMessageAsync(stream, MessageType.Hello,
            new Hello(Guid.NewGuid().ToString("D"), 1, NodeType.Client));
        var helloResp = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(helloResp);
        Assert.Equal(MessageType.HelloResponse, helloResp!.Type);

        await FrameCodec.WriteMessageAsync(stream, MessageType.Login,
            new Login(Guid.NewGuid().ToString("D"), "admin", "AdminPassword123!"));
        var loginFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(loginFrame);
        Assert.Equal(MessageType.LoginResponse, loginFrame!.Type);
        var loginResp = FrameSerialization.DeserializeJson<LoginResponse>(loginFrame.Payload);

        var emptyReqId = Guid.NewGuid().ToString("D");
        await FrameCodec.WriteMessageAsync(stream, MessageType.ReplicationStatus,
            new ReplicationStatus(emptyReqId, loginResp.Session, "", 0));
        var emptyErrFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(emptyErrFrame);
        Assert.Equal(MessageType.Error, emptyErrFrame!.Type);
        var emptyErr = FrameSerialization.DeserializeJson<ErrorResponse>(emptyErrFrame.Payload);
        Assert.Equal(emptyReqId, emptyErr.RequestId);
        Assert.Equal(ErrorCode.BadRequest, emptyErr.Code);

        var negReqId = Guid.NewGuid().ToString("D");
        await FrameCodec.WriteMessageAsync(stream, MessageType.ReplicationStatus,
            new ReplicationStatus(negReqId, loginResp.Session, "i-any", -1));
        var negErrFrame = await FrameCodec.ReadRawFrameAsync(stream);
        Assert.NotNull(negErrFrame);
        Assert.Equal(MessageType.Error, negErrFrame!.Type);
        var negErr = FrameSerialization.DeserializeJson<ErrorResponse>(negErrFrame.Payload);
        Assert.Equal(negReqId, negErr.RequestId);
        Assert.Equal(ErrorCode.BadRequest, negErr.Code);
    }

    [Fact]
    public async Task ReplicationStatus_ThreeNodeRaftCluster_FollowerRejectsAndClientRedirectsToLeader()
    {
        var baseDir = CreateTempDir();
        Directory.CreateDirectory(baseDir);

        var ports = AllocateDistinctFreePorts(6);
        var raftPorts = ports[..3];
        var clientPorts = ports[3..];
        var raftPeers = Enumerable.Range(0, 3)
            .Select(i => $"m{i + 1}=127.0.0.1:{raftPorts[i]}|127.0.0.1:{clientPorts[i]}")
            .ToArray();
        var endpoints = clientPorts.Select(p => $"127.0.0.1:{p}").ToArray();

        var hosts = new List<MetadataServerHost>(3);
        for (var i = 0; i < 3; i++)
        {
            var config = new MetadataServerConfig(
                NodeRole: "metadata",
                NodeId: $"m{i + 1}",
                ListenPort: clientPorts[i],
                AdvertiseHost: "127.0.0.1",
                MetadataEndpoints: endpoints,
                DataDir: Path.Combine(baseDir, $"m{i + 1}"),
                TokenKey: "0123456789abcdef0123456789abcdef",
                AdminUser: "admin",
                AdminPassword: "AdminPassword123!",
                RaftPort: raftPorts[i],
                RaftPeers: raftPeers,
                ReplicationFactor: 2,
                AllowSameHostReplicas: false);
            var host = new MetadataServerHost(config);
            hosts.Add(host);
            _disposables.Add(host);
        }

        await Task.WhenAll(hosts.Select(h => h.StartAsync()));

        MetadataServerHost? leaderHost = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            leaderHost = hosts.FirstOrDefault(h => h.Store is RaftMetadataStore { IsLeader: true });
            if (leaderHost is not null)
            {
                try
                {
                    if (await leaderHost.Store.FindUserByNameAsync("admin") is not null)
                        break;
                }
                catch (DfsException ex) when (ex.Code == ErrorCode.NotLeader)
                {
                    leaderHost = null;
                }
            }
            await Task.Delay(50);
        }

        Assert.NotNull(leaderHost);
        var followerHost = hosts.First(h => !ReferenceEquals(h, leaderHost));
        var leaderEndpoint = $"127.0.0.1:{leaderHost!.BoundPort}";
        var followerEndpoint = $"127.0.0.1:{followerHost.BoundPort}";

        var now = DateTime.UtcNow;
        await RegisterServerAsync(leaderHost.Store, "ds-1", "192.168.10.11:7001", now);
        await RegisterServerAsync(leaderHost.Store, "ds-2", "192.168.10.12:7001", now);
        var file = await SeedCommittedFileAsync(leaderHost.Store, "/raft-repl.bin",
            [("c-raft", 512, ["ds-1", "ds-2"])]);

        // 1. Direct TCP request to Raft follower must return NotLeader with leader hint (no stale read)
        using var leaderClient = new DfsClient(leaderEndpoint);
        await leaderClient.ConnectAsync();
        var loginResp = await leaderClient.LoginAsync("admin", "AdminPassword123!");

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync("127.0.0.1", followerHost.BoundPort);
            await using var stream = tcp.GetStream();
            await FrameCodec.WriteMessageAsync(stream, MessageType.Hello,
                new Hello(Guid.NewGuid().ToString("D"), 1, NodeType.Client));
            var helloResp = await FrameCodec.ReadRawFrameAsync(stream);
            Assert.NotNull(helloResp);
            Assert.Equal(MessageType.HelloResponse, helloResp!.Type);

            var reqId = Guid.NewGuid().ToString("D");
            await FrameCodec.WriteMessageAsync(stream, MessageType.ReplicationStatus,
                new ReplicationStatus(reqId, loginResp.Session, file.Id, 0));
            var errFrame = await FrameCodec.ReadRawFrameAsync(stream);
            Assert.NotNull(errFrame);
            Assert.Equal(MessageType.Error, errFrame!.Type);
            var err = FrameSerialization.DeserializeJson<ErrorResponse>(errFrame.Payload);
            Assert.Equal(reqId, err.RequestId);
            Assert.Equal(ErrorCode.NotLeader, err.Code);
            Assert.Equal(leaderEndpoint, err.Details?["leader"].GetString());
        }

        // 2. DfsClient targeting follower first automatically follows NotLeader redirect to leader
        var redirectClient = new DfsClient(new DfsClientOptions
        {
            MetadataEndpoints = [followerEndpoint, leaderEndpoint]
        });
        _disposables.Add(redirectClient);
        await redirectClient.LoginAsync("admin", "AdminPassword123!");

        var status = await redirectClient.GetReplicationStatusAsync(file.Id);
        Assert.Equal(ReplicationHealth.Healthy, status.Status);
        Assert.Equal(leaderEndpoint, redirectClient.ConnectedEndpoint);
        Assert.Equal("c-raft", Assert.Single(status.Chunks).ChunkId);
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dfs-repl-status-" + Guid.NewGuid().ToString("N"));
        _tempDirs.Add(dir);
        return dir;
    }

    private async Task<(MetadataServerHost Host, DfsClient Admin)> StartServerAsync(
        int replicationFactor, bool allowSameHostReplicas)
    {
        var dir = CreateTempDir();
        var config = new MetadataServerConfig(
            NodeRole: "metadata", NodeId: "meta-repl-" + Guid.NewGuid().ToString("N")[..6], ListenPort: 0,
            AdvertiseHost: "127.0.0.1", MetadataEndpoints: ["127.0.0.1:0"],
            DataDir: dir, TokenKey: "0123456789abcdef0123456789abcdef",
            AdminUser: "admin", AdminPassword: "AdminPassword123!",
            ReplicationFactor: replicationFactor,
            AllowSameHostReplicas: allowSameHostReplicas);
        var host = new MetadataServerHost(config);
        _disposables.Add(host);
        await host.StartAsync();

        var admin = await LoginAsync(host, "admin", "AdminPassword123!");
        return (host, admin);
    }

    private async Task<DfsClient> LoginAsync(MetadataServerHost host, string username, string password)
    {
        var client = new DfsClient($"127.0.0.1:{host.BoundPort}");
        _disposables.Add(client);
        await client.ConnectAsync();
        await client.LoginAsync(username, password);
        return client;
    }

    private static async Task RegisterServerAsync(IMetadataStore store, string nodeId, string address, DateTime at)
    {
        var res = await store.SubmitAsync(new RegisterDataServer(nodeId, address, 100L * 1024 * 1024, 90L * 1024 * 1024, at));
        Assert.True(res.Success, res.Message);
    }

    private static async Task<ItemInfo> SeedCommittedFileAsync(
        IMetadataStore store,
        string path,
        (string ChunkId, long Size, string[] ServerIds)[] chunks)
    {
        var now = DateTime.UtcNow;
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
            var sha = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(chunkId)));
            checksums.Add(new ChecksumInfo(chunkId, size, sha));
        }

        var chunkSize = chunks.Length > 1 ? (int)chunks[0].Size : 4 * 1024 * 1024;
        var uploadId = "up-" + Guid.NewGuid().ToString("N")[..8];
        var begin = await store.SubmitAsync(new Dfs.Shared.Commands.BeginUpload(
            uploadId, itemId, "root", name, "u-admin", totalSize, 0, chunkSize,
            new ValueList<PlannedChunk>(planned), now));
        Assert.True(begin.Success, begin.Message);

        var commit = await store.SubmitAsync(new Dfs.Shared.Commands.CommitUpload(
            uploadId, new ValueList<ChecksumInfo>(checksums), 5, now));
        Assert.True(commit.Success, commit.Message);

        return (await store.FindItemByIdAsync(itemId))!;
    }

    private static async Task<ItemInfo> SeedNewVersionAsync(
        IMetadataStore store,
        ItemInfo existingFile,
        int baseVersion,
        (string ChunkId, long Size, string[] ServerIds)[] chunks)
    {
        var now = DateTime.UtcNow;
        var totalSize = chunks.Sum(c => c.Size);
        var serverById = (await store.ListDataServersAsync()).ToDictionary(s => s.NodeId, StringComparer.Ordinal);
        var planned = new List<PlannedChunk>(chunks.Length);
        var checksums = new List<ChecksumInfo>(chunks.Length);

        for (var i = 0; i < chunks.Length; i++)
        {
            var (chunkId, size, serverIds) = chunks[i];
            var addresses = serverIds.Select(id => serverById[id].Address).ToList();
            planned.Add(new PlannedChunk(i, chunkId, new ValueList<string>(addresses)));
            var sha = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(chunkId)));
            checksums.Add(new ChecksumInfo(chunkId, size, sha));
        }

        var chunkSize = chunks.Length > 1 ? (int)chunks[0].Size : 4 * 1024 * 1024;
        var uploadId = "up-" + Guid.NewGuid().ToString("N")[..8];
        var begin = await store.SubmitAsync(new Dfs.Shared.Commands.BeginUpload(
            uploadId, existingFile.Id, "root", existingFile.Name, "u-admin", totalSize, baseVersion, chunkSize,
            new ValueList<PlannedChunk>(planned), now));
        Assert.True(begin.Success, begin.Message);

        var commit = await store.SubmitAsync(new Dfs.Shared.Commands.CommitUpload(
            uploadId, new ValueList<ChecksumInfo>(checksums), 5, now));
        Assert.True(commit.Success, commit.Message);

        return (await store.FindItemByIdAsync(existingFile.Id))!;
    }

    private static int[] AllocateDistinctFreePorts(int count)
    {
        var listeners = new List<TcpListener>(count);
        var ports = new int[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                listeners.Add(listener);
                ports[i] = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            return ports;
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }
    }

    private static Microsoft.Data.Sqlite.SqliteConnection OpenRawDb(string dbPath)
    {
        var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        return conn;
    }

    private sealed class RedirectOnReplicationReadStore(IMetadataStore inner, string leaderAddress) : IMetadataStore
    {
        public bool RedirectReplicationStatus { get; set; }

        private DfsException NotLeader() => new(ErrorCode.NotLeader, "Not leader.",
            new Dictionary<string, JsonElement> { ["leader"] = JsonSerializer.SerializeToElement(leaderAddress) });

        public Task<CommandResult> SubmitAsync(IMetadataCommand command, CancellationToken ct = default) =>
            inner.SubmitAsync(command, ct);

        public Task<ItemInfo?> FindItemByPathAsync(string path, CancellationToken ct = default) => inner.FindItemByPathAsync(path, ct);
        public Task<ItemInfo?> FindItemByIdAsync(string itemId, CancellationToken ct = default) => inner.FindItemByIdAsync(itemId, ct);
        public Task<IReadOnlyList<ItemInfo>> ListChildrenAsync(string folderId, CancellationToken ct = default) => inner.ListChildrenAsync(folderId, ct);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string itemId, CancellationToken ct = default) => inner.ListVersionsAsync(itemId, ct);
        public Task<IReadOnlyList<ChunkRecord>> GetVersionChunksAsync(string itemId, int version, CancellationToken ct = default) => inner.GetVersionChunksAsync(itemId, version, ct);
        public Task<IReadOnlyList<ChunkLocationRecord>> GetVersionChunkLocationsAsync(string itemId, int version, CancellationToken ct = default) =>
            RedirectReplicationStatus ? throw NotLeader() : inner.GetVersionChunkLocationsAsync(itemId, version, ct);
        public Task<UploadRecord?> FindUploadAsync(string uploadId, CancellationToken ct = default) => inner.FindUploadAsync(uploadId, ct);
        public Task<UserCredentials?> FindUserByNameAsync(string username, CancellationToken ct = default) => inner.FindUserByNameAsync(username, ct);
        public Task<UserCredentials?> FindUserByIdAsync(string userId, CancellationToken ct = default) => inner.FindUserByIdAsync(userId, ct);
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken ct = default) => inner.ListUsersAsync(ct);
    public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OrganizationInfo>>([]);
    public Task<OrganizationInfo?> FindOrganizationByIdAsync(string organizationId, CancellationToken cancellationToken = default) => Task.FromResult<OrganizationInfo?>(null);
    public Task<OrganizationInfo?> FindOrganizationBySlugAsync(string slug, CancellationToken cancellationToken = default) => Task.FromResult<OrganizationInfo?>(null);
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken ct = default) => inner.ListGroupsAsync(ct);
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default) => inner.ListRolesAsync(ct);
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? itemId, string? subjectId, bool systemOnly, CancellationToken ct = default) => inner.ListGrantsAsync(itemId, subjectId, systemOnly, ct);
        public Task<SessionRecord?> FindSessionAsync(string token, CancellationToken ct = default) => inner.FindSessionAsync(token, ct);
        public Task<IReadOnlyList<DataServerInfo>> ListDataServersAsync(CancellationToken ct = default) => inner.ListDataServersAsync(ct);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from, DateTime? to, string? userId, int limit, CancellationToken ct = default) => inner.ListAuditAsync(from, to, userId, limit, ct);
        public Task<WorkspaceRecord?> FindWorkspaceByUserIdAsync(string userId, CancellationToken ct = default) => inner.FindWorkspaceByUserIdAsync(userId, ct);
        public Task<WorkspaceRecord?> FindWorkspaceByItemIdAsync(string itemId, CancellationToken ct = default) => inner.FindWorkspaceByItemIdAsync(itemId, ct);
        public Task<long> GetWorkspacePendingBytesAsync(string userId, CancellationToken ct = default) => inner.GetWorkspacePendingBytesAsync(userId, ct);
    }
}
