using System.Net;
using System.Net.Sockets;
using Dfs.Consensus;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Tests.Contract;
using CreateFolder = Dfs.Shared.Commands.CreateFolder;
using CreateUser = Dfs.Shared.Commands.CreateUser;
using DeleteItem = Dfs.Shared.Commands.DeleteItem;
using RenameItem = Dfs.Shared.Commands.RenameItem;
using CommandBeginUpload = Dfs.Shared.Commands.BeginUpload;
using CommandCommitUpload = Dfs.Shared.Commands.CommitUpload;
using CreateRole = Dfs.Shared.Commands.CreateRole;
using CreateGroup = Dfs.Shared.Commands.CreateGroup;
using DeleteGroup = Dfs.Shared.Commands.DeleteGroup;
using SetGroupMember = Dfs.Shared.Commands.SetGroupMember;
using UpdateRole = Dfs.Shared.Commands.UpdateRole;

namespace Dfs.Tests.Consensus;

/// <summary>
/// Unit and 3-node loopback integration tests for S1-02 (ADR-0005 + Raft adapter behind <see cref="IMetadataStore"/>).
/// </summary>
[Collection("RaftCluster")]
public sealed class RaftMetadataStoreTests : IAsyncDisposable
{
    private const string RootId = "root";
    private static readonly DateTime T0 = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan ElectionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReplicationTimeout = TimeSpan.FromSeconds(10);

    private readonly List<TestCluster> _clusters = new();
    private readonly List<string> _tempDirs = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var cluster in _clusters)
        {
            await cluster.DisposeAsync();
        }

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
    public void CommandCodec_RoundTripsSupportedCommands()
    {
        IMetadataCommand[] commands =
        [
            new CreateFolder("f-1", RootId, "projects", "u-owner", T0),
            new CreateUser("u-1", "alice", "hash-value", "salt-value", T0),
            new RegisterDataServer("ds-1", "127.0.0.1:7101", 10L * 1024 * 1024 * 1024, 5L * 1024 * 1024 * 1024, T0),
            new UpdateHeartbeat("ds-1", 4L * 1024 * 1024 * 1024, 12, T0.AddSeconds(5)),
            new Dfs.Shared.Commands.ResetPassword("u-1", "new-hash", "new-salt", T0.AddSeconds(6)),
            new DeleteGroup("g-1", T0.AddSeconds(7)),
            new RemoveExcessReplica("ds-1", "c-0", 3, T0.AddSeconds(6)),
            new AddChunkLocation("ds-1", "c-0", T0.AddSeconds(7)),
            new RenameItem("f-1", "projects-renamed", T0.AddSeconds(10)),
            new DeleteItem("f-1", T0.AddSeconds(15)),
            new CommandBeginUpload(
                "up-1",
                "file-1",
                RootId,
                "report.pdf",
                "u-1",
                4096,
                0,
                2048,
                new ValueList<PlannedChunk>([new PlannedChunk(0, "c-0", new ValueList<string>(["ds-1", "ds-2"]))]),
                T0.AddSeconds(20)),
            new CommandCommitUpload(
                "up-1",
                new ValueList<ChecksumInfo>([new ChecksumInfo("c-0", 2048, "abc123")]),
                5,
                T0.AddSeconds(25)),
            new CreateRole(
                "role-custom",
                "Auditor",
                RoleScope.System,
                new ValueList<string>(["audit.view", "cluster.view"]),
                T0.AddSeconds(30)),
            new UpdateRole(
                "role-custom",
                new ValueList<string>(["audit.view"]),
                T0.AddSeconds(35)),
            new SetGrant(
                "grant-1",
                "role-custom",
                SubjectType.User,
                "u-1",
                null,
                T0.AddSeconds(40)),
            new RecordAudit("u-1", "CreateFolder", "/projects", true, T0.AddSeconds(45)),
        ];

        foreach (var command in commands)
        {
            Assert.True(CommandCodec.IsSupported(command), $"Expected {command.GetType().Name} to be supported by CommandCodec.");

            var payload = CommandCodec.Serialize(command);
            Assert.NotEmpty(payload);

            var roundTripped = CommandCodec.Deserialize(payload);
            Assert.Equal(command, roundTripped);
        }
    }

    [Fact]
    public async Task ThreeNodeCluster_ElectsLeader_AndCommitsCommandWithQuorum()
    {
        var cluster = await StartThreeNodeClusterAsync();
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        Assert.True(leader.Store.IsLeader);
        Assert.False(string.IsNullOrWhiteSpace(leader.Store.LeaderAddress));
        Assert.Equal(leader.ClientAddress, leader.Store.LeaderAddress);
        Assert.True(leader.Store.CurrentTerm > 0);

        // Wait until all 3 nodes converge on the elected leader view.
        await WaitUntilAsync(
            () => Task.FromResult(cluster.Nodes.All(n => n.Store.LeaderAddress == leader.ClientAddress)),
            ElectionTimeout,
            "All 3 nodes should recognize the same leader.");

        var nodes = leader.Store.GetMetadataNodes();
        Assert.Equal(3, nodes.Count);
        Assert.Equal(1, nodes.Count(n => n.Role == MetadataNodeRole.Leader && n.IsLeader));
        Assert.Equal(2, nodes.Count(n => n.Role == MetadataNodeRole.Follower && !n.IsLeader));
        Assert.All(nodes, n => Assert.Equal(MetadataNodeHealth.Alive, n.Health));

        // Commit a valid folder command on the leader.
        var createResult = await leader.Store.SubmitAsync(new CreateFolder("f-docs", RootId, "docs", "u-owner", T0));
        Assert.True(createResult.Success, $"Expected CreateFolder to succeed, got {createResult.Error}: {createResult.Message}");
        Assert.True(createResult.Seq > 0);

        var leaderItem = await leader.Store.FindItemByPathAsync("/docs");
        Assert.NotNull(leaderItem);
        Assert.Equal("f-docs", leaderItem!.Id);

        // Verify replication to all 3 SQLite state adapters.
        await WaitUntilAsync(async () =>
        {
            foreach (var node in cluster.Nodes)
            {
                var item = await node.State.FindItemByPathAsync("/docs");
                if (item is null || item.Id != "f-docs")
                {
                    return false;
                }
            }

            return true;
        }, ReplicationTimeout, "Committed folder should be replicated to all 3 SQLite databases.");

        Assert.True((await leader.Store.SubmitAsync(new CreateUser("u-group", "group-user", "hash", "salt", T0))).Success);
        Assert.True((await leader.Store.SubmitAsync(new CreateGroup("g-raft", "Raft group", T0))).Success);
        Assert.True((await leader.Store.SubmitAsync(new SetGroupMember("g-raft", "u-group", true, T0))).Success);
        Assert.True((await leader.Store.SubmitAsync(new CreateRole("r-raft-viewer", "Raft viewer", RoleScope.Item,
            new ValueList<string>(["item.list"]), T0))).Success);
        Assert.True((await leader.Store.SubmitAsync(new SetGrant("gr-raft", "r-raft-viewer", SubjectType.Group,
            "g-raft", "f-docs", T0))).Success);
        var deleteGroup = await leader.Store.SubmitAsync(new DeleteGroup("g-raft", T0.AddSeconds(1)));
        Assert.True(deleteGroup.Success);
        await WaitUntilAsync(async () =>
        {
            foreach (var node in cluster.Nodes)
            {
                if (node.State.AppliedSeq() < deleteGroup.Seq ||
                    (await node.State.ListGroupsAsync()).Any(g => g.Id == "g-raft") ||
                    (await node.State.ListGrantsAsync(null, null, false)).Any(g => g.Id == "gr-raft") ||
                    (await node.State.ListUsersAsync()).Any(u => u.Id == "u-group" && u.GroupIds.Contains("g-raft")))
                    return false;
            }
            return true;
        }, ReplicationTimeout, "Deleted group, memberships and grants should converge on all Raft nodes.");

        Assert.True((await leader.Store.SubmitAsync(new CreateSession("raft-session", "u-group",
            T0.AddHours(1), T0))).Success);
        var reset = await leader.Store.SubmitAsync(new Dfs.Shared.Commands.ResetPassword("u-group", "new-hash",
            "new-salt", T0.AddSeconds(2)));
        Assert.True(reset.Success);
        await WaitUntilAsync(async () =>
        {
            foreach (var node in cluster.Nodes)
            {
                if (node.State.AppliedSeq() < reset.Seq ||
                    await node.State.FindSessionAsync("raft-session") is not null)
                    return false;
            }
            return true;
        }, ReplicationTimeout, "Password reset should revoke the user's session on all Raft nodes.");

        // Invalid duplicate folder should be rejected cleanly without destabilizing the cluster.
        var duplicate = await leader.Store.SubmitAsync(new CreateFolder("f-docs-dup", RootId, "docs", "u-owner", T0.AddSeconds(1)));
        Assert.False(duplicate.Success);
        Assert.Equal(ErrorCode.AlreadyExists, duplicate.Error);
        Assert.True(leader.Store.IsLeader);
    }

    [Fact]
    public async Task ThreeNodeCluster_FollowerWriteAndRead_ReturnsNotLeaderWithLeaderAddress()
    {
        var cluster = await StartThreeNodeClusterAsync();
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);

        await WaitUntilAsync(
            () => Task.FromResult(cluster.Nodes.All(n => n.Store.LeaderAddress == leader.ClientAddress)),
            ElectionTimeout,
            "Followers should learn LeaderAddress.");

        var follower = cluster.Nodes.First(n => !n.Store.IsLeader);

        // Write on follower returns CommandResult.Fail(ErrorCode.NotLeader) with details["leader"].
        var writeResult = await follower.Store.SubmitAsync(new CreateFolder("f-fol", RootId, "blocked", "u-owner", T0));
        Assert.False(writeResult.Success);
        Assert.Equal(ErrorCode.NotLeader, writeResult.Error);
        Assert.NotNull(writeResult.Details);
        Assert.True(writeResult.Details!.TryGetValue("leader", out var writeLeaderElement));
        Assert.Equal(leader.Store.LeaderAddress, writeLeaderElement.GetString());

        // Read on follower throws DfsException(ErrorCode.NotLeader) with Details["leader"].
        var ex = await Assert.ThrowsAsync<DfsException>(() => follower.Store.FindItemByPathAsync("/"));
        Assert.Equal(ErrorCode.NotLeader, ex.Code);
        Assert.NotNull(ex.Details);
        Assert.True(ex.Details!.TryGetValue("leader", out var readLeaderElement));
        Assert.Equal(leader.Store.LeaderAddress, readLeaderElement.GetString());
    }

    [Fact]
    public async Task ThreeNodeCluster_OneNodeDown_StillCommitsWithTwoOfThreeQuorum()
    {
        var cluster = await StartThreeNodeClusterAsync();
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);
        var followerToStop = cluster.Nodes.First(n => !n.Store.IsLeader);

        await followerToStop.StopAsync();

        var result = await leader.Store.SubmitAsync(new CreateFolder("f-quorum2", RootId, "still-works", "u-owner", T0));
        Assert.True(result.Success, $"Expected commit with 2/3 quorum to succeed, got {result.Error}: {result.Message}");
        Assert.True(result.Seq > 0);

        var item = await leader.Store.FindItemByPathAsync("/still-works");
        Assert.NotNull(item);
        Assert.Equal("f-quorum2", item!.Id);
    }

    [Fact]
    public async Task ThreeNodeCluster_TwoNodesDown_CannotCommitWithoutQuorum()
    {
        var cluster = await StartThreeNodeClusterAsync();
        var leader = await cluster.WaitForLeaderAsync(ElectionTimeout);
        var followers = cluster.Nodes.Where(n => !n.Store.IsLeader).ToList();
        Assert.Equal(2, followers.Count);

        foreach (var follower in followers)
        {
            await follower.StopAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var result = await leader.Store.SubmitAsync(
                new CreateFolder("f-no-quorum", RootId, "cannot-commit", "u-owner", T0),
                cts.Token);

            Assert.False(result.Success, "Commit must not succeed when only 1 of 3 nodes is alive.");
        }
        catch (OperationCanceledException)
        {
            // Expected when leader waits for unavailable quorum until cancellation.
        }
        catch (DfsException ex)
        {
            Assert.NotEqual(ErrorCode.Internal, ex.Code);
        }
    }

    [Fact]
    public async Task ThreeNodeCluster_LeaderFailover_ElectsNewLeaderAndPreservesCommittedData()
    {
        var cluster = await StartThreeNodeClusterAsync();
        var initialLeader = await cluster.WaitForLeaderAsync(ElectionTimeout);
        var initialTerm = initialLeader.Store.CurrentTerm;

        var preFailoverResult = await initialLeader.Store.SubmitAsync(
            new CreateFolder("f-before", RootId, "before-failover", "u-owner", T0));
        Assert.True(preFailoverResult.Success);
        Assert.True(preFailoverResult.Seq > 0);

        // Stop the initial leader to trigger failover among the remaining 2 nodes.
        await initialLeader.StopAsync();

        var survivors = cluster.Nodes.Where(n => n.NodeId != initialLeader.NodeId).ToList();
        Assert.Equal(2, survivors.Count);

        TestNode? newLeader = null;
        await WaitUntilAsync(() =>
        {
            newLeader = survivors.FirstOrDefault(n => n.Store.IsLeader);
            return Task.FromResult(newLeader is not null);
        }, ElectionTimeout, "Remaining 2 nodes should elect a new leader after initial leader stops.");

        Assert.NotNull(newLeader);
        Assert.NotEqual(initialLeader.NodeId, newLeader!.NodeId);
        Assert.True(newLeader.Store.CurrentTerm >= initialTerm);

        // Committed data from before failover must be immediately readable via linearizable read on the new leader.
        var beforeItem = await newLeader.Store.FindItemByPathAsync("/before-failover");
        Assert.NotNull(beforeItem);
        Assert.Equal("f-before", beforeItem!.Id);

        // New writes must succeed on the new leader.
        var postFailoverResult = await newLeader.Store.SubmitAsync(
            new CreateFolder("f-after", RootId, "after-failover", "u-owner", T0.AddSeconds(5)));
        Assert.True(postFailoverResult.Success, $"Expected post-failover write to succeed, got {postFailoverResult.Error}: {postFailoverResult.Message}");
        Assert.True(postFailoverResult.Seq > preFailoverResult.Seq);

        var afterItem = await newLeader.Store.FindItemByPathAsync("/after-failover");
        Assert.NotNull(afterItem);
        Assert.Equal("f-after", afterItem!.Id);
    }

    [Fact]
    public void Adr0005_ExistsAndIsLinkedInAdrReadme()
    {
        var adrPath = Path.Combine(ContractSupport.RepoRoot, "docs", "adr", "0005-raft-library-dotnext.md");
        Assert.True(File.Exists(adrPath), $"ADR-0005 not found at {adrPath}");

        var adrContent = File.ReadAllText(adrPath);
        Assert.Contains("DotNext.Net.Cluster", adrContent, StringComparison.Ordinal);
        Assert.Contains("Accepted", adrContent, StringComparison.Ordinal);

        var readmePath = Path.Combine(ContractSupport.RepoRoot, "docs", "adr", "README.md");
        Assert.True(File.Exists(readmePath), $"ADR README not found at {readmePath}");

        var readmeContent = File.ReadAllText(readmePath);
        Assert.Contains("0005-raft-library-dotnext.md", readmeContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreeNodeCluster_RestartFollowerWithExistingWalAndSqlite_ReplaysIdempotentlyAndCommitsNewData()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dfs-raft-restart-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        _tempDirs.Add(baseDir);

        var ports = AllocateDistinctFreePorts(6);
        var raftPorts = ports[..3];
        var clientPorts = ports[3..];

        var peers = Enumerable.Range(0, 3)
            .Select(i => new RaftPeerConfig(
                NodeId: $"meta-{i + 1}",
                RaftEndPoint: new IPEndPoint(IPAddress.Loopback, raftPorts[i]),
                ClientAddress: $"127.0.0.1:{clientPorts[i]}"))
            .ToList();

        var optionsList = new RaftClusterOptions[3];
        var dbPaths = new string[3];
        var nodes = new List<TestNode>(3);

        for (var i = 0; i < 3; i++)
        {
            var nodeDir = Path.Combine(baseDir, $"node-{i + 1}");
            var walDir = Path.Combine(nodeDir, "wal");
            Directory.CreateDirectory(walDir);
            dbPaths[i] = Path.Combine(nodeDir, "metadata.db");

            var endpoint = new IPEndPoint(IPAddress.Loopback, raftPorts[i]);
            optionsList[i] = new RaftClusterOptions(
                NodeId: peers[i].NodeId,
                ListenEndPoint: endpoint,
                PublicRaftEndPoint: endpoint,
                ClientAddress: peers[i].ClientAddress,
                Peers: peers,
                WalDirectory: walDir,
                LowerElectionTimeoutMs: 1000,
                UpperElectionTimeoutMs: 2000,
                HeartbeatThreshold: 0.5);

            var state = new SqliteRaftStateAdapter(dbPaths[i]);
            var store = new RaftMetadataStore(optionsList[i], state);
            nodes.Add(new TestNode(peers[i].NodeId, peers[i].ClientAddress, state, store));
        }

        TestNode? restartedNode = null;
        try
        {
            await Task.WhenAll(nodes.Select(n => n.Store.StartAsync()));

            TestNode? leader = null;
            await WaitUntilAsync(() =>
            {
                leader = nodes.FirstOrDefault(n => n.Store.IsLeader);
                return Task.FromResult(leader is not null);
            }, ElectionTimeout, "Cluster failed to elect a leader.");

            var preRestart = await leader!.Store.SubmitAsync(
                new CreateFolder("f-pre-restart", RootId, "pre-restart", "u-owner", T0));
            Assert.True(preRestart.Success, $"Expected pre-restart commit to succeed, got {preRestart.Error}: {preRestart.Message}");

            var followerIndex = nodes.FindIndex(n => !n.Store.IsLeader);
            Assert.True(followerIndex >= 0);
            var follower = nodes[followerIndex];

            await WaitUntilAsync(async () =>
            {
                var item = await follower.State.FindItemByPathAsync("/pre-restart");
                return item is not null && item.Id == "f-pre-restart";
            }, ReplicationTimeout, "Follower should receive /pre-restart before stopping.");

            // Stop and dispose follower while keeping its WAL directory and metadata.db intact.
            await follower.StopAsync();
            await follower.Store.DisposeAsync();
            follower.State.Dispose();

            // Restart follower reusing the exact same WalDirectory and metadata.db.
            var restartedState = new SqliteRaftStateAdapter(dbPaths[followerIndex]);
            var restartedStore = new RaftMetadataStore(optionsList[followerIndex], restartedState);
            restartedNode = new TestNode(peers[followerIndex].NodeId, peers[followerIndex].ClientAddress, restartedState, restartedStore);
            nodes[followerIndex] = restartedNode;
            await restartedStore.StartAsync();

            // Commit a new folder after follower restart and verify consistent replication without duplicate-key errors.
            var activeLeader = nodes.FirstOrDefault(n => n.Store.IsLeader);
            if (activeLeader is null)
            {
                await WaitUntilAsync(() =>
                {
                    activeLeader = nodes.FirstOrDefault(n => n.Store.IsLeader);
                    return Task.FromResult(activeLeader is not null);
                }, ElectionTimeout, "Cluster should have an active leader after follower restart.");
            }

            var postRestart = await activeLeader!.Store.SubmitAsync(
                new CreateFolder("f-post-restart", RootId, "post-restart", "u-owner", T0.AddSeconds(5)));
            Assert.True(postRestart.Success, $"Expected post-restart commit to succeed, got {postRestart.Error}: {postRestart.Message}");

            await WaitUntilAsync(async () =>
            {
                var pre = await restartedNode.State.FindItemByPathAsync("/pre-restart");
                var post = await restartedNode.State.FindItemByPathAsync("/post-restart");
                return pre is not null && pre.Id == "f-pre-restart" &&
                       post is not null && post.Id == "f-post-restart";
            }, ReplicationTimeout, "Restarted follower should preserve /pre-restart and replicate /post-restart.");
        }
        finally
        {
            foreach (var node in nodes)
            {
                try { await node.StopAsync(); } catch { }
                try { await node.Store.DisposeAsync(); } catch { }
                try { node.State.Dispose(); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetMetadataNodes_TracksAliveDownAndRecoveryAcrossStopAndRestart()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dfs-raft-health-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        _tempDirs.Add(baseDir);

        var ports = AllocateDistinctFreePorts(6);
        var raftPorts = ports[..3];
        var clientPorts = ports[3..];
        var peers = Enumerable.Range(0, 3)
            .Select(i => new RaftPeerConfig(
                NodeId: $"m{i + 1}",
                RaftEndPoint: new IPEndPoint(IPAddress.Loopback, raftPorts[i]),
                ClientAddress: $"127.0.0.1:{clientPorts[i]}"))
            .ToList();

        var optionsList = new RaftClusterOptions[3];
        var walDirs = new string[3];
        var dbPaths = new string[3];
        var states = new SqliteRaftStateAdapter[3];
        var stores = new RaftMetadataStore[3];

        for (var i = 0; i < 3; i++)
        {
            var nodeDir = Path.Combine(baseDir, $"m{i + 1}");
            walDirs[i] = Path.Combine(nodeDir, "wal");
            Directory.CreateDirectory(walDirs[i]);
            dbPaths[i] = Path.Combine(nodeDir, "metadata.db");

            var endpoint = new IPEndPoint(IPAddress.Loopback, raftPorts[i]);
            optionsList[i] = new RaftClusterOptions(
                NodeId: peers[i].NodeId,
                ListenEndPoint: endpoint,
                PublicRaftEndPoint: endpoint,
                ClientAddress: peers[i].ClientAddress,
                Peers: peers,
                WalDirectory: walDirs[i],
                LowerElectionTimeoutMs: 150,
                UpperElectionTimeoutMs: 300,
                HeartbeatThreshold: 0.5);

            states[i] = new SqliteRaftStateAdapter(dbPaths[i]);
            stores[i] = new RaftMetadataStore(optionsList[i], states[i]);
        }

        try
        {
            // Before StartAsync, cluster is not initialized -> health must be Unknown.
            Assert.All(stores[0].GetMetadataNodes(), n => Assert.Equal(MetadataNodeHealth.Unknown, n.Health));

            await Task.WhenAll(stores.Select(s => s.StartAsync()));

            // Case 1: All 3 nodes running -> all 3 Alive once heartbeats converge.
            RaftMetadataStore? leader = null;
            await WaitUntilAsync(() =>
            {
                leader = stores.FirstOrDefault(s => s.IsLeader);
                if (leader is null)
                {
                    return Task.FromResult(false);
                }

                var snapshot = leader.GetMetadataNodes();
                return Task.FromResult(snapshot.Count == 3 && snapshot.All(n => n.Health == MetadataNodeHealth.Alive));
            }, ElectionTimeout, "All 3 running metadata nodes should report Alive.");

            // Case 2: Stop m1 -> surviving nodes elect a leader and report m1 as Down.
            await stores[0].StopAsync();
            await stores[0].DisposeAsync();
            states[0].Dispose();

            var survivors = new[] { stores[1], stores[2] };
            RaftMetadataStore? newLeader = null;
            await WaitUntilAsync(() =>
            {
                newLeader = survivors.FirstOrDefault(s => s.IsLeader);
                if (newLeader is null)
                {
                    return Task.FromResult(false);
                }

                var snapshot = newLeader.GetMetadataNodes();
                var m1 = snapshot.Single(n => n.NodeId == "m1");
                var m2 = snapshot.Single(n => n.NodeId == "m2");
                var m3 = snapshot.Single(n => n.NodeId == "m3");
                return Task.FromResult(
                    m1.Health == MetadataNodeHealth.Down &&
                    m1.Role == MetadataNodeRole.Follower &&
                    m2.Health == MetadataNodeHealth.Alive &&
                    m3.Health == MetadataNodeHealth.Alive);
            }, ElectionTimeout, "Stopped node m1 should be reported as Down while survivors are Alive.");

            // Case 3: Cluster continues committing while m1 stays Down; m1 must stay Down.
            var writeResult = await newLeader!.SubmitAsync(new CreateFolder("f-health-check", RootId, "health-check", "u-owner", T0));
            Assert.True(writeResult.Success, $"Expected commit on 2/3 quorum to succeed, got {writeResult.Error}: {writeResult.Message}");

            var afterWrite = newLeader.GetMetadataNodes();
            Assert.Equal(MetadataNodeHealth.Down, afterWrite.Single(n => n.NodeId == "m1").Health);

            // Case 4: Restart m1 -> m1 transitions back to Alive with Follower role.
            states[0] = new SqliteRaftStateAdapter(dbPaths[0]);
            stores[0] = new RaftMetadataStore(optionsList[0], states[0]);
            await stores[0].StartAsync();

            await WaitUntilAsync(() =>
            {
                var currentLeader = stores.FirstOrDefault(s => s.IsLeader);
                if (currentLeader is null)
                {
                    return Task.FromResult(false);
                }

                var snapshot = currentLeader.GetMetadataNodes();
                var m1 = snapshot.Single(n => n.NodeId == "m1");
                return Task.FromResult(m1.Health == MetadataNodeHealth.Alive && m1.Role == MetadataNodeRole.Follower);
            }, ElectionTimeout, "Restarted node m1 should return to Alive as Follower.");
        }
        finally
        {
            for (var i = 0; i < 3; i++)
            {
                try { await stores[i].StopAsync(); } catch { }
                try { await stores[i].DisposeAsync(); } catch { }
                try { states[i].Dispose(); } catch { }
            }
        }
    }

    [Fact]
    public async Task ThreeNodeMetadataServerHost_SeedsBuiltInRolesAndAdminAfterElection()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dfs-raft-host-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        _tempDirs.Add(baseDir);

        var ports = AllocateDistinctFreePorts(6);
        var raftPorts = ports[..3];
        var clientPorts = ports[3..];
        var raftPeers = Enumerable.Range(0, 3)
            .Select(i => $"m{i + 1}=127.0.0.1:{raftPorts[i]}|127.0.0.1:{clientPorts[i]}")
            .ToArray();
        var endpoints = clientPorts.Select(p => $"127.0.0.1:{p}").ToArray();

        var hosts = new List<MetadataServerHost>(3);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var nodeDir = Path.Combine(baseDir, $"m{i + 1}");
                var config = new MetadataServerConfig(
                    NodeRole: "metadata",
                    NodeId: $"m{i + 1}",
                    ListenPort: clientPorts[i],
                    AdvertiseHost: "127.0.0.1",
                    MetadataEndpoints: endpoints,
                    DataDir: nodeDir,
                    TokenKey: "test-secret-key-0123456789abcdef",
                    AdminUser: "admin",
                    AdminPassword: "AdminPassword123!",
                    RaftPort: raftPorts[i],
                    RaftPeers: raftPeers);

                hosts.Add(new MetadataServerHost(config));
            }

            await Task.WhenAll(hosts.Select(h => h.StartAsync()));

            await WaitUntilAsync(async () =>
            {
                var leaderHost = hosts.FirstOrDefault(h => h.Store is RaftMetadataStore { IsLeader: true });
                if (leaderHost is null)
                {
                    return false;
                }

                try
                {
                    var roles = await leaderHost.Store.ListRolesAsync();
                    var admin = await leaderHost.Store.FindUserByNameAsync("admin");
                    return roles.Count >= 4 && admin is not null;
                }
                catch (DfsException ex) when (ex.Code == ErrorCode.NotLeader)
                {
                    return false;
                }
            }, ElectionTimeout, "3-node MetadataServerHost cluster should seed built-in roles and admin user after leader election.");

            Assert.All(hosts, h => Assert.True(h.IsRunning));
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task ThreeNodeMetadataServerHost_ClusterStatusDetails_ReturnsPerNodeHealthOverTcp()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dfs-raft-tcp-health-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        _tempDirs.Add(baseDir);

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
            var nodeDir = Path.Combine(baseDir, $"m{i + 1}");
            var config = new MetadataServerConfig(
                NodeRole: "metadata",
                NodeId: $"m{i + 1}",
                ListenPort: clientPorts[i],
                AdvertiseHost: "127.0.0.1",
                MetadataEndpoints: endpoints,
                DataDir: nodeDir,
                TokenKey: "test-secret-key-0123456789abcdef",
                AdminUser: "admin",
                AdminPassword: "AdminPassword123!",
                RaftPort: raftPorts[i],
                RaftPeers: raftPeers);

            hosts.Add(new MetadataServerHost(config));
        }

        try
        {
            await Task.WhenAll(hosts.Select(h => h.StartAsync()));

            await WaitUntilAsync(async () =>
            {
                var leaderHost = hosts.FirstOrDefault(h => h.Store is RaftMetadataStore { IsLeader: true });
                if (leaderHost is null)
                {
                    return false;
                }

                try
                {
                    return await leaderHost.Store.FindUserByNameAsync("admin") is not null;
                }
                catch (DfsException ex) when (ex.Code == ErrorCode.NotLeader)
                {
                    return false;
                }
            }, ElectionTimeout, "Cluster should elect leader and seed admin user.");

            await using var client = new Dfs.Client.Core.DfsClient(endpoints);
            await client.ConnectAsync();
            await client.LoginAsync("admin", "AdminPassword123!");

            await WaitUntilAsync(async () =>
            {
                var status = await client.ClusterStatusDetailsAsync();
                return status.MetadataNodes is { Count: 3 } nodes &&
                       nodes.All(n => n.Health == MetadataNodeHealth.Alive) &&
                       nodes.Count(n => n.IsLeader) == 1;
            }, ElectionTimeout, "All 3 nodes should report Alive over TCP ClusterStatus.");

            // Stop m2 while m1 and m3 remain running.
            await hosts[1].StopAsync();
            await hosts[1].DisposeAsync();

            await WaitUntilAsync(async () =>
            {
                try
                {
                    var status = await client.ClusterStatusDetailsAsync();
                    if (status.MetadataNodes is not { Count: 3 } nodes)
                    {
                        return false;
                    }

                    var m1 = nodes.Single(n => n.NodeId == "m1");
                    var m2 = nodes.Single(n => n.NodeId == "m2");
                    var m3 = nodes.Single(n => n.NodeId == "m3");
                    return m2.Health == MetadataNodeHealth.Down &&
                           m1.Health == MetadataNodeHealth.Alive &&
                           m3.Health == MetadataNodeHealth.Alive &&
                           nodes.Count(n => n.IsLeader) == 1;
                }
                catch (DfsException ex) when (ex.Code is ErrorCode.Unavailable or ErrorCode.NotLeader)
                {
                    return false;
                }
            }, ElectionTimeout, "Stopped m2 should report Down while m1 and m3 report Alive over TCP ClusterStatus.");
        }
        finally
        {
            foreach (var host in hosts)
            {
                try { await host.DisposeAsync(); } catch { }
            }
        }
    }

    private async Task<TestCluster> StartThreeNodeClusterAsync()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dfs-raft-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        _tempDirs.Add(baseDir);

        var ports = AllocateDistinctFreePorts(6);
        var raftPorts = ports[..3];
        var clientPorts = ports[3..];

        var peers = Enumerable.Range(0, 3)
            .Select(i => new RaftPeerConfig(
                NodeId: $"meta-{i + 1}",
                RaftEndPoint: new IPEndPoint(IPAddress.Loopback, raftPorts[i]),
                ClientAddress: $"127.0.0.1:{clientPorts[i]}"))
            .ToList();

        var nodes = new List<TestNode>(3);
        for (var i = 0; i < 3; i++)
        {
            var nodeDir = Path.Combine(baseDir, $"node-{i + 1}");
            var walDir = Path.Combine(nodeDir, "wal");
            Directory.CreateDirectory(walDir);
            var dbPath = Path.Combine(nodeDir, "metadata.db");

            var endpoint = new IPEndPoint(IPAddress.Loopback, raftPorts[i]);
            var options = new RaftClusterOptions(
                NodeId: peers[i].NodeId,
                ListenEndPoint: endpoint,
                PublicRaftEndPoint: endpoint,
                ClientAddress: peers[i].ClientAddress,
                Peers: peers,
                WalDirectory: walDir,
                LowerElectionTimeoutMs: 150,
                UpperElectionTimeoutMs: 300,
                HeartbeatThreshold: 0.5);

            var state = new SqliteRaftStateAdapter(dbPath);
            var store = new RaftMetadataStore(options, state);
            nodes.Add(new TestNode(peers[i].NodeId, peers[i].ClientAddress, state, store));
        }

        var cluster = new TestCluster(nodes);
        _clusters.Add(cluster);

        await Task.WhenAll(nodes.Select(n => n.Store.StartAsync()));
        return cluster;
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

        public TestNode(string nodeId, string clientAddress, SqliteRaftStateAdapter state, RaftMetadataStore store)
        {
            NodeId = nodeId;
            ClientAddress = clientAddress;
            State = state;
            Store = store;
        }

        public string NodeId { get; }
        public string ClientAddress { get; }
        public SqliteRaftStateAdapter State { get; }
        public RaftMetadataStore Store { get; }

        public async Task StopAsync()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            await Store.StopAsync();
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
                return Task.FromResult(leader is not null);
            }, timeout, "Cluster failed to elect a leader.");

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
