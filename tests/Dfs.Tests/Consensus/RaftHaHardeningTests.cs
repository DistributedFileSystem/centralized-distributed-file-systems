using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dfs.Consensus;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using CreateFolder = Dfs.Shared.Commands.CreateFolder;
using Microsoft.Data.Sqlite;

namespace Dfs.Tests.Consensus;

/// <summary>
/// Hardening tests for HA-05 (snapshot atomicity and I/O fault tolerance),
/// HA-06 (real applied CommandResult tracking without false Ok fallback),
/// and HA-12 (bounded operation timeouts under quorum loss and endpoint normalization).
/// </summary>
[Collection("RaftCluster")]
public sealed class RaftHaHardeningTests : IAsyncDisposable
{
    private const string RootId = "root";
    private static readonly DateTime T0 = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan ElectionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReplicationTimeout = TimeSpan.FromSeconds(20);

    private readonly List<TestCluster> _clusters = new();
    private readonly List<string> _tempDirs = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var cluster in _clusters)
        {
            await cluster.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();

        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task HA05_TakeLocalSnapshot_IoFailure_DoesNotCrashApplyPump_AndSubsequentCommandsCommit()
    {
        var cluster = await StartThreeNodeClusterAsync(
            snapshotIntervalOps: 2,
            applierFactory: (_, inner) => new FaultInjectingApplier(inner) { FailBackupWithIoException = true });
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        for (var i = 1; i <= 5; i++)
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder($"f-io-{i:D2}", RootId, $"io-folder-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /io-folder-{i:D2} to succeed despite snapshot IOException, got {result.Error}: {result.Message}");
        }

        var leaderApplier = (FaultInjectingApplier)leader.Applier;
        Assert.True(leaderApplier.BackupAttemptCount >= 1, "Expected TakeLocalSnapshot to invoke BackupTo at least once.");
        Assert.Equal(0L, leader.Store.LastSnapshotIndex);

        var lastFolder = await leader.Store.FindItemByPathAsync("/io-folder-05");
        Assert.NotNull(lastFolder);
        Assert.Equal("f-io-05", lastFolder!.Id);

        Assert.Empty(Directory.GetFiles(leader.SnapshotDir, "*.tmp"));

        foreach (var node in cluster.Nodes)
        {
            ((FaultInjectingApplier)node.Applier).FailBackupWithIoException = false;
        }

        for (var i = 6; i <= 8; i++)
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder($"f-io-{i:D2}", RootId, $"io-folder-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /io-folder-{i:D2} to succeed after recovery, got {result.Error}: {result.Message}");
        }

        await WaitUntilAsync(
            () => Task.FromResult(leader.Store.LastSnapshotIndex > 0),
            SnapshotTimeout,
            $"Expected leader snapshot creation to recover after I/O failure cleared (LastSnapshotIndex={leader.Store.LastSnapshotIndex}).");
    }

    [Fact]
    public async Task HA05_InstallIncomingSnapshot_PersistsDbFileBeforeRestoreFromSnapshot()
    {
        var cluster = await StartThreeNodeClusterAsync(snapshotIntervalOps: 3);
        await cluster.WaitForLeaderAsync(ElectionTimeout);

        var node3 = cluster.Nodes[2];
        await node3.StopAndDisposeAsync();

        var survivors = cluster.Nodes.Where(n => n.NodeId != node3.NodeId).ToList();
        var activeLeader = await WaitForLeaderAmongAsync(survivors, ElectionTimeout);

        for (var i = 1; i <= 10; i++)
        {
            var result = await activeLeader.Store.SubmitAsync(
                new CreateFolder($"f-inst-{i:D2}", RootId, $"inst-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /inst-{i:D2} to succeed, got {result.Error}: {result.Message}");
        }

        await WaitUntilAsync(
            () => Task.FromResult(activeLeader.Store.LastSnapshotIndex >= 6),
            SnapshotTimeout,
            $"Expected surviving leader to compact log (LastSnapshotIndex={activeLeader.Store.LastSnapshotIndex}).");

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(node3.NodeDir))
        {
            Directory.Delete(node3.NodeDir, recursive: true);
        }

        Directory.CreateDirectory(node3.WalDir);
        Directory.CreateDirectory(node3.SnapshotDir);

        FaultInjectingApplier? spyApplier = null;
        await node3.RestartFreshAsync(
            snapshotIntervalOps: 0,
            applierFactory: inner =>
            {
                spyApplier = new FaultInjectingApplier(inner);
                return spyApplier;
            });

        await WaitUntilAsync(
            () => Task.FromResult(node3.Store.LastSnapshotIndex > 0 && spyApplier is not null && spyApplier.RestoredSnapshotPaths.Count > 0),
            ReplicationTimeout,
            "Expected wiped follower to install incoming snapshot from leader.");

        Assert.NotNull(spyApplier);
        var restoredPath = spyApplier!.RestoredSnapshotPaths[0];
        var restoredFileName = Path.GetFileName(restoredPath);

        Assert.StartsWith("snapshot-", restoredFileName, StringComparison.Ordinal);
        Assert.EndsWith(".db", restoredFileName, StringComparison.Ordinal);
        Assert.DoesNotContain(".tmp", restoredFileName, StringComparison.Ordinal);
        Assert.True(spyApplier.RestoredFileExistedAtCallTime[0], "Persisted snapshot-{index}-{term}.db must already exist on disk when RestoreFromSnapshot is invoked.");
        Assert.True(File.Exists(restoredPath), "Persisted snapshot-{index}-{term}.db must remain on disk after install.");
    }

    [Fact]
    public async Task HA06_SubmitAsync_ReturnsRealValidationFailure_EvenWhenApplyTcsContextIsAbsent()
    {
        const string rejectFolderName = "late-reject-folder";
        const string rejectMessage = "Deterministic apply-time conflict";

        var cluster = await StartThreeNodeClusterAsync(
            snapshotIntervalOps: 100,
            applierFactory: (_, inner) => new FaultInjectingApplier(inner)
            {
                LateRejectFolderName = rejectFolderName,
                LateRejectResult = CommandResult.Fail(ErrorCode.Conflict, rejectMessage),
            });
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        var submitResult = await leader.Store.SubmitAsync(
            new CreateFolder("f-late-reject", RootId, rejectFolderName, "u-owner", T0.AddSeconds(1)));

        Assert.False(submitResult.Success);
        Assert.Equal(ErrorCode.Conflict, submitResult.Error);
        Assert.Equal(rejectMessage, submitResult.Message);

        var appliedSeq = leader.Applier.AppliedSeq();
        Assert.True(appliedSeq > 0);

        var resolveMethod = typeof(RaftMetadataStore).GetMethod(
            "ResolveCommittedResultAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(resolveMethod);

        var uncompletedTcs = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolvedTask = (Task<CommandResult>)resolveMethod!.Invoke(
            leader.Store,
            [uncompletedTcs, appliedSeq - 1, appliedSeq])!;
        var resolvedResult = await resolvedTask;

        Assert.False(resolvedResult.Success);
        Assert.Equal(ErrorCode.Conflict, resolvedResult.Error);
        Assert.Equal(rejectMessage, resolvedResult.Message);

        var missingResultTask = (Task<CommandResult>)resolveMethod.Invoke(
            leader.Store,
            [uncompletedTcs, appliedSeq, appliedSeq + 999])!;
        var missingResult = await missingResultTask;

        Assert.False(missingResult.Success);
        Assert.True(
            missingResult.Error is ErrorCode.Unavailable or ErrorCode.NotLeader,
            $"Expected Unavailable or NotLeader when commit outcome is unverified, got {missingResult.Error}.");
    }

    [Fact]
    public async Task HA12_QuorumLoss_WriteAndReadBarrier_FailFastWithinOperationTimeout()
    {
        var opTimeout = TimeSpan.FromSeconds(2);
        var cluster = await StartThreeNodeClusterAsync(
            snapshotIntervalOps: 100,
            operationTimeout: opTimeout);
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        var initialWrite = await leader.Store.SubmitAsync(
            new CreateFolder("f-healthy", RootId, "healthy", "u-owner", T0.AddSeconds(1)));
        Assert.True(initialWrite.Success, $"Initial write failed: {initialWrite.Error}: {initialWrite.Message}");

        var followers = cluster.Nodes.Where(n => n.NodeId != leader.NodeId).ToList();
        foreach (var follower in followers)
        {
            await follower.StopAndDisposeAsync();
        }

        var writeSw = Stopwatch.StartNew();
        var writeResult = await leader.Store.SubmitAsync(
            new CreateFolder("f-no-quorum", RootId, "no-quorum", "u-owner", T0.AddSeconds(2)));
        writeSw.Stop();

        Assert.False(writeResult.Success);
        Assert.True(
            writeResult.Error is ErrorCode.Unavailable or ErrorCode.NotLeader,
            $"Expected Unavailable or NotLeader on quorum loss write, got {writeResult.Error}: {writeResult.Message}");
        Assert.True(
            writeSw.Elapsed < TimeSpan.FromSeconds(8),
            $"Write under quorum loss should fail fast within bounded timeout, took {writeSw.Elapsed}.");

        var readSw = Stopwatch.StartNew();
        var readEx = await Assert.ThrowsAsync<DfsException>(() => leader.Store.FindItemByPathAsync("/healthy"));
        readSw.Stop();

        Assert.True(
            readEx.Code is ErrorCode.Unavailable or ErrorCode.NotLeader,
            $"Expected Unavailable or NotLeader on quorum loss read, got {readEx.Code}: {readEx.Message}");
        Assert.True(
            readSw.Elapsed < TimeSpan.FromSeconds(8),
            $"Read barrier under quorum loss should fail fast within bounded timeout, took {readSw.Elapsed}.");
    }

    [Fact]
    public void HA12_EndpointsEqual_And_NormalizeHost_HandleIpv4Ipv6AndHostnamesConsistently()
    {
        var endpointsEqual = typeof(RaftMetadataStore).GetMethod(
            "EndpointsEqual",
            BindingFlags.Static | BindingFlags.NonPublic);
        var normalizeHost = typeof(RaftMetadataStore).GetMethod(
            "NormalizeHost",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(endpointsEqual);
        Assert.NotNull(normalizeHost);

        bool AreEqual(EndPoint a, EndPoint b) => (bool)endpointsEqual!.Invoke(null, [a, b])!;
        string Norm(string host) => (string)normalizeHost!.Invoke(null, [host])!;

        Assert.Equal("127.0.0.1", Norm("localhost"));
        Assert.Equal("127.0.0.1", Norm("LOCALHOST."));
        Assert.Equal("127.0.0.1", Norm("::1"));
        Assert.Equal("127.0.0.1", Norm("[::1]"));
        Assert.Equal("127.0.0.1", Norm("::ffff:127.0.0.1"));
        Assert.Equal("127.0.0.1", Norm("[::ffff:127.0.0.1]"));

        Assert.True(AreEqual(new IPEndPoint(IPAddress.Loopback, 6000), new DnsEndPoint("localhost", 6000)));
        Assert.True(AreEqual(new IPEndPoint(IPAddress.IPv6Loopback, 6000), new DnsEndPoint("LOCALHOST.", 6000)));
        Assert.True(AreEqual(new IPEndPoint(IPAddress.Parse("::ffff:10.0.0.5"), 6000), new IPEndPoint(IPAddress.Parse("10.0.0.5"), 6000)));
        Assert.True(AreEqual(new DnsEndPoint("[::ffff:10.0.0.5]", 6000), new IPEndPoint(IPAddress.Parse("10.0.0.5"), 6000)));
        Assert.True(AreEqual(new IPEndPoint(IPAddress.Parse("2001:0db8:0000::0001"), 6000), new DnsEndPoint("[2001:db8::1]", 6000)));
        Assert.True(AreEqual(new DnsEndPoint("Metadata-1.dfs.local.", 6000), new DnsEndPoint("metadata-1.dfs.local", 6000)));

        Assert.False(AreEqual(new IPEndPoint(IPAddress.Loopback, 6000), new IPEndPoint(IPAddress.Loopback, 6001)));
        Assert.False(AreEqual(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 6000), new IPEndPoint(IPAddress.Loopback, 6000)));
        Assert.False(AreEqual(new DnsEndPoint("metadata-1.dfs.local", 6000), new DnsEndPoint("metadata-2.dfs.local", 6000)));
    }

    private async Task<TestCluster> StartThreeNodeClusterAsync(
        int snapshotIntervalOps,
        TimeSpan? operationTimeout = null,
        Func<string, IMetadataStateApplier, IMetadataStateApplier>? applierFactory = null)
    {
        var baseDir = CreateTempDir("dfs-raft-ha-");
        var ports = AllocateDistinctFreeTcpPorts(3);
        var peers = new List<RaftPeerConfig>(3);
        for (var i = 0; i < 3; i++)
        {
            var nodeId = $"m{i + 1}";
            var endpoint = new IPEndPoint(IPAddress.Loopback, ports[i]);
            peers.Add(new RaftPeerConfig(nodeId, endpoint, $"http://127.0.0.1:{9100 + i}"));
        }

        var nodes = new List<TestNode>(3);
        for (var i = 0; i < 3; i++)
        {
            var peer = peers[i];
            var nodeDir = Path.Combine(baseDir, peer.NodeId);
            var walDir = Path.Combine(nodeDir, "wal");
            var snapshotDir = Path.Combine(nodeDir, "snapshots");
            var dbPath = Path.Combine(nodeDir, "metadata.db");
            Directory.CreateDirectory(walDir);
            Directory.CreateDirectory(snapshotDir);

            var options = new RaftClusterOptions(
                NodeId: peer.NodeId,
                ListenEndPoint: (IPEndPoint)peer.RaftEndPoint,
                PublicRaftEndPoint: peer.RaftEndPoint,
                ClientAddress: peer.ClientAddress,
                Peers: peers,
                WalDirectory: walDir,
                LowerElectionTimeoutMs: 150,
                UpperElectionTimeoutMs: 300,
                HeartbeatThreshold: 0.5,
                SnapshotDirectory: snapshotDir,
                SnapshotIntervalOps: snapshotIntervalOps,
                OperationTimeout: operationTimeout);

            IMetadataStateApplier baseApplier = new SqliteRaftStateAdapter(dbPath);
            var applier = applierFactory is not null ? applierFactory(peer.NodeId, baseApplier) : baseApplier;
            var store = new RaftMetadataStore(options, applier);
            nodes.Add(new TestNode(peer.NodeId, nodeDir, walDir, snapshotDir, dbPath, options, applier, store));
        }

        var cluster = new TestCluster(nodes);
        _clusters.Add(cluster);
        await Task.WhenAll(nodes.Select(n => n.Store.StartAsync()));
        return cluster;
    }

    private string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    private static int[] AllocateDistinctFreeTcpPorts(int count)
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

    private static async Task<TestNode> WaitForLeaderAmongAsync(IReadOnlyList<TestNode> nodes, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var leader = nodes.FirstOrDefault(n => n.Store.IsLeader);
            if (leader is not null)
            {
                return leader;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"No Raft leader elected within {timeout.TotalSeconds:F1}s.");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string failureMessage)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail(failureMessage);
    }

    private sealed class TestNode
    {
        public TestNode(
            string nodeId,
            string nodeDir,
            string walDir,
            string snapshotDir,
            string dbPath,
            RaftClusterOptions options,
            IMetadataStateApplier applier,
            RaftMetadataStore store)
        {
            NodeId = nodeId;
            NodeDir = nodeDir;
            WalDir = walDir;
            SnapshotDir = snapshotDir;
            DbPath = dbPath;
            Options = options;
            Applier = applier;
            Store = store;
        }

        public string NodeId { get; }
        public string NodeDir { get; }
        public string WalDir { get; }
        public string SnapshotDir { get; }
        public string DbPath { get; }
        public RaftClusterOptions Options { get; private set; }
        public IMetadataStateApplier Applier { get; private set; }
        public RaftMetadataStore Store { get; private set; }

        public async Task StopAndDisposeAsync()
        {
            await Store.StopAsync();
            await Store.DisposeAsync();
        }

        public async Task RestartFreshAsync(
            int snapshotIntervalOps,
            Func<IMetadataStateApplier, IMetadataStateApplier>? applierFactory = null)
        {
            Options = Options with { SnapshotIntervalOps = snapshotIntervalOps };
            IMetadataStateApplier baseApplier = new SqliteRaftStateAdapter(DbPath);
            Applier = applierFactory is not null ? applierFactory(baseApplier) : baseApplier;
            Store = new RaftMetadataStore(Options, Applier);
            await Store.StartAsync();
        }
    }

    private sealed class TestCluster : IAsyncDisposable
    {
        public TestCluster(List<TestNode> nodes) => Nodes = nodes;

        public List<TestNode> Nodes { get; }

        public Task<TestNode> WaitForLeaderAsync(TimeSpan timeout) => WaitForLeaderAmongAsync(Nodes, timeout);

        public async ValueTask DisposeAsync()
        {
            foreach (var node in Nodes)
            {
                try
                {
                    await node.Store.DisposeAsync();
                }
                catch
                {
                }
            }
        }
    }

    private sealed class FaultInjectingApplier : IMetadataStateApplier
    {
        private readonly IMetadataStateApplier _inner;
        private int _backupAttempts;
        private int _lateRejectSeen;

        public FaultInjectingApplier(IMetadataStateApplier inner) => _inner = inner;

        public bool FailBackupWithIoException { get; set; }
        public int BackupAttemptCount => Volatile.Read(ref _backupAttempts);
        public string? LateRejectFolderName { get; set; }
        public CommandResult? LateRejectResult { get; set; }
        public List<string> RestoredSnapshotPaths { get; } = new();
        public List<bool> RestoredFileExistedAtCallTime { get; } = new();

        public long AppliedSeq() => _inner.AppliedSeq();

        public CommandResult? Validate(IMetadataCommand command)
        {
            if (LateRejectFolderName is not null &&
                LateRejectResult is not null &&
                command is CreateFolder cf &&
                string.Equals(cf.Name, LateRejectFolderName, StringComparison.Ordinal))
            {
                var callNum = Interlocked.Increment(ref _lateRejectSeen);
                if (callNum >= 2)
                {
                    return LateRejectResult;
                }

                return null;
            }

            return _inner.Validate(command);
        }

        public void Apply(long seq, IMetadataCommand command) => _inner.Apply(seq, command);

        public void AdvanceAppliedSeq(long seq) => _inner.AdvanceAppliedSeq(seq);

        public void BackupTo(string destinationPath)
        {
            Interlocked.Increment(ref _backupAttempts);
            if (FailBackupWithIoException)
            {
                throw new IOException("Simulated disk full during TakeLocalSnapshot.");
            }

            _inner.BackupTo(destinationPath);
        }

        public void RestoreFromSnapshot(string snapshotPath)
        {
            RestoredSnapshotPaths.Add(snapshotPath);
            RestoredFileExistedAtCallTime.Add(File.Exists(snapshotPath));
            _inner.RestoreFromSnapshot(snapshotPath);
        }

        public void Dispose() => _inner.Dispose();

        public Task<ItemInfo?> FindItemByPathAsync(string path, CancellationToken cancellationToken = default) => _inner.FindItemByPathAsync(path, cancellationToken);
        public Task<ItemInfo?> FindItemByIdAsync(string itemId, CancellationToken cancellationToken = default) => _inner.FindItemByIdAsync(itemId, cancellationToken);
        public Task<IReadOnlyList<ItemInfo>> ListChildrenAsync(string folderId, CancellationToken cancellationToken = default) => _inner.ListChildrenAsync(folderId, cancellationToken);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string itemId, CancellationToken cancellationToken = default) => _inner.ListVersionsAsync(itemId, cancellationToken);
        public Task<IReadOnlyList<ChunkRecord>> GetVersionChunksAsync(string itemId, int version, CancellationToken cancellationToken = default) => _inner.GetVersionChunksAsync(itemId, version, cancellationToken);
        public Task<IReadOnlyList<ChunkLocationRecord>> GetVersionChunkLocationsAsync(string itemId, int version, CancellationToken cancellationToken = default) => _inner.GetVersionChunkLocationsAsync(itemId, version, cancellationToken);
        public Task<UploadRecord?> FindUploadAsync(string uploadId, CancellationToken cancellationToken = default) => _inner.FindUploadAsync(uploadId, cancellationToken);
        public Task<UserCredentials?> FindUserByNameAsync(string username, CancellationToken cancellationToken = default) => _inner.FindUserByNameAsync(username, cancellationToken);
        public Task<UserCredentials?> FindUserByIdAsync(string userId, CancellationToken cancellationToken = default) => _inner.FindUserByIdAsync(userId, cancellationToken);
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default) => _inner.ListUsersAsync(cancellationToken);
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default) => _inner.ListGroupsAsync(cancellationToken);
        public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => _inner.ListOrganizationsAsync(cancellationToken);
        public Task<OrganizationInfo?> FindOrganizationByIdAsync(string organizationId, CancellationToken cancellationToken = default) => _inner.FindOrganizationByIdAsync(organizationId, cancellationToken);
        public Task<OrganizationInfo?> FindOrganizationBySlugAsync(string slug, CancellationToken cancellationToken = default) => _inner.FindOrganizationBySlugAsync(slug, cancellationToken);
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default) => _inner.ListRolesAsync(cancellationToken);
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? itemId, string? subjectId, bool systemOnly, CancellationToken cancellationToken = default) => _inner.ListGrantsAsync(itemId, subjectId, systemOnly, cancellationToken);
        public Task<SessionRecord?> FindSessionAsync(string token, CancellationToken cancellationToken = default) => _inner.FindSessionAsync(token, cancellationToken);
        public Task<IReadOnlyList<DataServerInfo>> ListDataServersAsync(CancellationToken cancellationToken = default) => _inner.ListDataServersAsync(cancellationToken);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from, DateTime? to, string? userId, int limit, CancellationToken cancellationToken = default) => _inner.ListAuditAsync(from, to, userId, limit, cancellationToken);
        public Task<WorkspaceRecord?> FindWorkspaceByUserIdAsync(string userId, CancellationToken cancellationToken = default) => _inner.FindWorkspaceByUserIdAsync(userId, cancellationToken);
        public Task<WorkspaceRecord?> FindWorkspaceByItemIdAsync(string itemId, CancellationToken cancellationToken = default) => _inner.FindWorkspaceByItemIdAsync(itemId, cancellationToken);
        public Task<long> GetWorkspacePendingBytesAsync(string userId, CancellationToken cancellationToken = default) => _inner.GetWorkspacePendingBytesAsync(userId, cancellationToken);
    }
}
