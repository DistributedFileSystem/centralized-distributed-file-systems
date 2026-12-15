using System.Net;
using System.Net.Sockets;
using Dfs.Consensus;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Microsoft.Data.Sqlite;

namespace Dfs.Tests.Consensus;

/// <summary>
/// TDD tests for S1-03 (Issue #48): SQLite snapshot creation, Raft log compaction,
/// InstallSnapshot catch-up for new/wiped nodes, and corrupt snapshot rejection.
/// </summary>
[Collection("RaftCluster")]
public sealed class RaftSnapshotCompactionTests : IAsyncDisposable
{
    private const string RootId = "root";
    private static readonly DateTime T0 = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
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
    public async Task Leader_CreatesSqliteSnapshotAndCompactsLog_WhenSnapshotIntervalReached()
    {
        var cluster = await StartThreeNodeClusterAsync(snapshotIntervalOps: 4);
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        for (var i = 1; i <= 9; i++)
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder($"f-{i:D2}", RootId, $"folder-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /folder-{i:D2} to succeed, got {result.Error}: {result.Message}");
        }

        await WaitUntilAsync(
            () => Task.FromResult(leader.Store.LastSnapshotIndex >= 4),
            SnapshotTimeout,
            $"Leader should create a SQLite snapshot once SnapshotIntervalOps=4 is reached (actual LastSnapshotIndex={leader.Store.LastSnapshotIndex}).");

        var snapshotFiles = Directory.GetFiles(leader.SnapshotDir, "*.db", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
        Assert.NotEmpty(snapshotFiles);

        var latestSnapshot = snapshotFiles[0];
        Assert.True(new FileInfo(latestSnapshot).Length > 0, "Snapshot .db file must not be empty.");

        // Verify SQLite integrity via PRAGMA quick_check.
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = latestSnapshot,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        await using (var conn = new SqliteConnection(csb.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check;";
            var checkResult = Convert.ToString(await cmd.ExecuteScalarAsync());
            Assert.Equal("ok", checkResult);
        }

        // Verify the snapshot DB contains the committed items without mutating the snapshot file in-place.
        var inspectDir = CreateTempDir("dfs-snap-inspect-");
        var inspectDb = Path.Combine(inspectDir, "snapshot-copy.db");
        File.Copy(latestSnapshot, inspectDb, overwrite: true);

        using var snapshotState = new SqliteRaftStateAdapter(inspectDb);
        var firstItem = await snapshotState.FindItemByPathAsync("/folder-01");
        Assert.NotNull(firstItem);
        Assert.Equal("f-01", firstItem!.Id);

        var presentCount = 0;
        for (var i = 1; i <= 9; i++)
        {
            var item = await snapshotState.FindItemByPathAsync($"/folder-{i:D2}");
            if (item is not null && item.Id == $"f-{i:D2}")
            {
                presentCount++;
            }
        }

        Assert.True(presentCount >= 3, $"Expected at least 3 committed folders in snapshot, found {presentCount}.");
    }

    [Fact]
    public async Task NewNode_CatchesUpFromSqliteSnapshot_AfterLogCompaction()
    {
        var cluster = await StartThreeNodeClusterAsync(snapshotIntervalOps: 3);
        await cluster.WaitForLeaderAsync(ElectionTimeout);

        // Stop node 3 (m3) completely before committing 10 operations on the 2/3 surviving quorum.
        var node3 = cluster.Nodes[2];
        await node3.StopAndDisposeAsync();

        var survivors = cluster.Nodes.Where(n => n.NodeId != node3.NodeId).ToList();
        var activeLeader = await WaitForLeaderAmongAsync(survivors, ElectionTimeout);

        for (var i = 1; i <= 10; i++)
        {
            var result = await activeLeader.Store.SubmitAsync(
                new CreateFolder($"f-snap-{i:D2}", RootId, $"snap-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /snap-{i:D2} to succeed on 2/3 quorum, got {result.Error}: {result.Message}");
        }

        await WaitUntilAsync(
            () => Task.FromResult(activeLeader.Store.LastSnapshotIndex >= 6),
            SnapshotTimeout,
            $"Surviving leader should compact old WAL entries into a SQLite snapshot (LastSnapshotIndex >= 6, actual={activeLeader.Store.LastSnapshotIndex}).");

        var leaderSnapshotBeforeJoin = activeLeader.Store.LastSnapshotIndex;

        // Wipe node 3's WAL directory, snapshot directory, and SQLite DB to simulate a brand-new node joining from scratch.
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(node3.NodeDir))
        {
            Directory.Delete(node3.NodeDir, recursive: true);
        }

        Directory.CreateDirectory(node3.WalDir);
        Directory.CreateDirectory(node3.SnapshotDir);

        // Disable local snapshot creation on node 3 (snapshotIntervalOps: 0) so any non-zero
        // LastSnapshotIndex proves catch-up came from Raft InstallSnapshot rather than a local snapshot.
        await node3.RestartFreshAsync(snapshotIntervalOps: 0);

        // Verify node 3 catches up via InstallSnapshot and receives both earliest compacted and latest entries.
        await WaitUntilAsync(async () =>
        {
            if (node3.Store.LastSnapshotIndex < leaderSnapshotBeforeJoin)
            {
                return false;
            }

            var first = await node3.State.FindItemByPathAsync("/snap-01");
            var last = await node3.State.FindItemByPathAsync("/snap-10");
            return first is not null && first.Id == "f-snap-01" &&
                   last is not null && last.Id == "f-snap-10";
        }, ReplicationTimeout, $"Wiped node {node3.NodeId} should catch up via InstallSnapshot (LastSnapshotIndex >= {leaderSnapshotBeforeJoin}) and contain /snap-01 and /snap-10.");

        Assert.True(node3.Store.LastSnapshotIndex >= leaderSnapshotBeforeJoin);

        // Stop the initial leader and verify the remaining 2 nodes (including node 3) elect a leader and serve data immediately.
        await activeLeader.StopAsync();

        var remaining = cluster.Nodes.Where(n => n.NodeId != activeLeader.NodeId).ToList();
        var newLeader = await WaitForLeaderAmongAsync(remaining, ElectionTimeout);

        var snap01 = await newLeader.Store.FindItemByPathAsync("/snap-01");
        var snap10 = await newLeader.Store.FindItemByPathAsync("/snap-10");
        Assert.NotNull(snap01);
        Assert.Equal("f-snap-01", snap01!.Id);
        Assert.NotNull(snap10);
        Assert.Equal("f-snap-10", snap10!.Id);
    }

    [Fact]
    public async Task NodeRestart_AfterDeletingSqlite_RestoresFromSnapshotAndReplaysRemainingWal()
    {
        var cluster = await StartThreeNodeClusterAsync(snapshotIntervalOps: 3);
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);
        var target = cluster.Nodes.First(n => n.NodeId != leader.NodeId);

        for (var i = 1; i <= 7; i++)
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder($"f-rec-{i:D2}", RootId, $"rec-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /rec-{i:D2} to succeed, got {result.Error}: {result.Message}");
        }

        await WaitUntilAsync(async () =>
        {
            if (target.Store.LastSnapshotIndex < 3)
            {
                return false;
            }

            var rec07 = await target.State.FindItemByPathAsync("/rec-07");
            return rec07 is not null && rec07.Id == "f-rec-07";
        }, SnapshotTimeout, $"Follower {target.NodeId} should persist a snapshot (LastSnapshotIndex >= 3) and apply /rec-07.");

        for (var i = 8; i <= 9; i++)
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder($"f-rec-{i:D2}", RootId, $"rec-{i:D2}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /rec-{i:D2} to succeed, got {result.Error}: {result.Message}");
        }

        await WaitUntilAsync(async () =>
        {
            var rec09 = await target.State.FindItemByPathAsync("/rec-09");
            return rec09 is not null && rec09.Id == "f-rec-09";
        }, ReplicationTimeout, $"Follower {target.NodeId} should apply /rec-09 before restart.");

        await target.StopAndDisposeAsync();

        // Delete ONLY SQLite DB and sidecars while preserving WalDir and SnapshotDir.
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { target.DbPath, target.DbPath + "-wal", target.DbPath + "-shm", target.DbPath + "-journal" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        // Restart keeping WalDir and SnapshotDir, with local snapshots disabled so LastSnapshotIndex
        // immediately after restart proves RestoreAsync loaded the persisted snapshot from disk.
        await target.RestartFreshAsync(snapshotIntervalOps: 0);

        Assert.True(
            target.Store.LastSnapshotIndex >= 3,
            $"Expected RestoreAsync to load persisted snapshot from disk (LastSnapshotIndex >= 3, actual={target.Store.LastSnapshotIndex}).");

        await WaitUntilAsync(async () =>
        {
            var rec01 = await target.State.FindItemByPathAsync("/rec-01");
            var rec09 = await target.State.FindItemByPathAsync("/rec-09");
            return rec01 is not null && rec01.Id == "f-rec-01" &&
                   rec09 is not null && rec09.Id == "f-rec-09";
        }, ReplicationTimeout, $"Restarted follower {target.NodeId} should contain pre-snapshot /rec-01 and post-snapshot WAL-replayed /rec-09.");

        var restoredFirst = await target.State.FindItemByPathAsync("/rec-01");
        var restoredLast = await target.State.FindItemByPathAsync("/rec-09");
        Assert.NotNull(restoredFirst);
        Assert.Equal("f-rec-01", restoredFirst!.Id);
        Assert.NotNull(restoredLast);
        Assert.Equal("f-rec-09", restoredLast!.Id);
    }

    [Fact]
    public async Task SqliteRaftStateAdapter_RestoreFromSnapshot_RejectsCorruptFileWithoutCorruptingExistingDb()
    {
        var tempDir = CreateTempDir("dfs-snap-corrupt-");
        var dbPath = Path.Combine(tempDir, "metadata.db");
        var corruptPath = Path.Combine(tempDir, "corrupt.db");

        using var adapter = new SqliteRaftStateAdapter(dbPath);
        adapter.Apply(1, new CreateFolder("f-intact", RootId, "intact", "u-owner", T0));

        var before = await adapter.FindItemByPathAsync("/intact");
        Assert.NotNull(before);
        Assert.Equal("f-intact", before!.Id);

        await File.WriteAllBytesAsync(corruptPath, "corrupt-not-a-valid-sqlite-database-payload-0123456789"u8.ToArray());

        Assert.Throws<InvalidDataException>(() => adapter.RestoreFromSnapshot(corruptPath));

        var after = await adapter.FindItemByPathAsync("/intact");
        Assert.NotNull(after);
        Assert.Equal("f-intact", after!.Id);
        Assert.Equal(1, adapter.AppliedSeq());
    }

    [Fact]
    public async Task ClusterRestart_AfterWalCompactionDeletesPage0_RestoresFromSnapshotWithoutMissingPage()
    {
        const int totalOps = 220;
        var cluster = await StartThreeNodeClusterAsync(snapshotIntervalOps: 50);
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        for (var i = 1; i <= totalOps; i++)
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder($"f-compact-{i:D3}", RootId, $"compact-{i:D3}", "u-owner", T0.AddSeconds(i)));
            Assert.True(result.Success, $"Expected CreateFolder /compact-{i:D3} to succeed, got {result.Error}: {result.Message}");
        }

        // Wait until all 3 nodes have compacted WAL metadata page 0 away.
        await WaitUntilAsync(() =>
        {
            var allCompacted = cluster.Nodes.All(n =>
                n.Store.LastSnapshotIndex >= 150 &&
                !File.Exists(Path.Combine(n.WalDir, "metadata", "0")));
            return Task.FromResult(allCompacted);
        }, SnapshotTimeout, "All 3 nodes should persist snapshots and compact WAL metadata page 0.");

        // Stop and dispose all 3 nodes, preserving WalDir, SnapshotDir, and metadata.db.
        await Task.WhenAll(cluster.Nodes.Select(n => n.StopAndDisposeAsync()));

        // Restart all 3 nodes from existing disk state (simulating docker compose up -d --build).
        await Task.WhenAll(cluster.Nodes.Select(n => n.RestartFreshAsync()));

        // Calling StartAsync again on an already-started store must be idempotent.
        await cluster.Nodes[0].Store.StartAsync();

        var restartedLeader = await cluster.WaitForLeaderAsync(ElectionTimeout);
        var first = await restartedLeader.Store.FindItemByPathAsync("/compact-001");
        var middle = await restartedLeader.Store.FindItemByPathAsync("/compact-110");
        var last = await restartedLeader.Store.FindItemByPathAsync($"/compact-{totalOps:D3}");

        Assert.NotNull(first);
        Assert.Equal("f-compact-001", first!.Id);
        Assert.NotNull(middle);
        Assert.Equal("f-compact-110", middle!.Id);
        Assert.NotNull(last);
        Assert.Equal($"f-compact-{totalOps:D3}", last!.Id);
    }

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private async Task<TestCluster> StartThreeNodeClusterAsync(int snapshotIntervalOps)
    {
        var baseDir = CreateTempDir("dfs-raft-snap-test-");

        var ports = AllocateDistinctFreePorts(6);
        var raftPorts = ports[..3];
        var clientPorts = ports[3..];

        var peers = Enumerable.Range(0, 3)
            .Select(i => new RaftPeerConfig(
                NodeId: $"m{i + 1}",
                RaftEndPoint: new IPEndPoint(IPAddress.Loopback, raftPorts[i]),
                ClientAddress: $"127.0.0.1:{clientPorts[i]}"))
            .ToList();

        var nodes = new List<TestNode>(3);
        for (var i = 0; i < 3; i++)
        {
            var nodeDir = Path.Combine(baseDir, $"m{i + 1}");
            var walDir = Path.Combine(nodeDir, "wal");
            var snapshotDir = Path.Combine(nodeDir, "snapshots");
            Directory.CreateDirectory(walDir);
            Directory.CreateDirectory(snapshotDir);
            var dbPath = Path.Combine(nodeDir, "metadata.db");

            var endpoint = new IPEndPoint(IPAddress.Loopback, raftPorts[i]);
            var options = new RaftClusterOptions(
                NodeId: peers[i].NodeId,
                ListenEndPoint: endpoint,
                PublicRaftEndPoint: endpoint,
                ClientAddress: peers[i].ClientAddress,
                Peers: peers,
                WalDirectory: walDir,
                LowerElectionTimeoutMs: 1000,
                UpperElectionTimeoutMs: 2000,
                HeartbeatThreshold: 0.5,
                SnapshotDirectory: snapshotDir,
                SnapshotIntervalOps: snapshotIntervalOps);

            var state = new SqliteRaftStateAdapter(dbPath);
            var store = new RaftMetadataStore(options, state);
            nodes.Add(new TestNode(peers[i].NodeId, peers[i].ClientAddress, nodeDir, walDir, snapshotDir, dbPath, options, state, store));
        }

        var cluster = new TestCluster(nodes);
        _clusters.Add(cluster);

        await Task.WhenAll(nodes.Select(n => n.Store.StartAsync()));
        return cluster;
    }

    private static async Task<TestNode> WaitForLeaderAmongAsync(IReadOnlyList<TestNode> candidates, TimeSpan timeout)
    {
        TestNode? leader = null;
        await WaitUntilAsync(() =>
        {
            leader = candidates.FirstOrDefault(n => n.Store.IsLeader);
            return Task.FromResult(
                leader is not null &&
                candidates.All(n => n.Store.LeaderAddress == leader.ClientAddress));
        }, timeout, "Surviving nodes failed to elect and converge on a leader.");

        return leader!;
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
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }

        return ports;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout, string message)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Timed out after {timeout.TotalSeconds:F1}s: {message}");
    }

    private sealed class TestNode
    {
        private bool _stopped;

        public TestNode(
            string nodeId,
            string clientAddress,
            string nodeDir,
            string walDir,
            string snapshotDir,
            string dbPath,
            RaftClusterOptions options,
            SqliteRaftStateAdapter state,
            RaftMetadataStore store)
        {
            NodeId = nodeId;
            ClientAddress = clientAddress;
            NodeDir = nodeDir;
            WalDir = walDir;
            SnapshotDir = snapshotDir;
            DbPath = dbPath;
            Options = options;
            State = state;
            Store = store;
        }

        public string NodeId { get; }
        public string ClientAddress { get; }
        public string NodeDir { get; }
        public string WalDir { get; }
        public string SnapshotDir { get; }
        public string DbPath { get; }
        public RaftClusterOptions Options { get; }
        public SqliteRaftStateAdapter State { get; private set; }
        public RaftMetadataStore Store { get; private set; }

        public async Task StopAsync()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            await Store.StopAsync();
        }

        public async Task StopAndDisposeAsync()
        {
            await StopAsync();
            await Store.DisposeAsync();
            State.Dispose();
        }

        public async Task RestartFreshAsync(int? snapshotIntervalOps = null)
        {
            var restartOptions = snapshotIntervalOps.HasValue
                ? Options with { SnapshotIntervalOps = snapshotIntervalOps.Value }
                : Options;
            State = new SqliteRaftStateAdapter(DbPath);
            Store = new RaftMetadataStore(restartOptions, State);
            _stopped = false;
            await Store.StartAsync();
        }
    }

    private sealed class TestCluster : IAsyncDisposable
    {
        public TestCluster(IReadOnlyList<TestNode> nodes)
        {
            Nodes = nodes;
        }

        public IReadOnlyList<TestNode> Nodes { get; }

        public async Task<TestNode> WaitForLeaderAsync(TimeSpan timeout)
        {
            TestNode? leader = null;
            await WaitUntilAsync(() =>
            {
                leader = Nodes.FirstOrDefault(n => n.Store.IsLeader);
                return Task.FromResult(
                    leader is not null &&
                    Nodes.All(n => n.Store.LeaderAddress == leader.ClientAddress));
            }, timeout, "Cluster failed to elect and converge on a leader.");

            return leader!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var node in Nodes)
            {
                try
                {
                    await node.StopAsync();
                }
                catch
                {
                }

                try
                {
                    await node.Store.DisposeAsync();
                }
                catch
                {
                }

                try
                {
                    node.State.Dispose();
                }
                catch
                {
                }
            }
        }
    }
}
