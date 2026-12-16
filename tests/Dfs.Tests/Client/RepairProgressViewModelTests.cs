using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.Models;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Fakes;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Xunit;

namespace Dfs.Tests.Client;

public sealed class RepairProgressViewModelTests
{
    private static DataServerInfo AliveServer(string id, string host = "192.168.10.11") =>
        new(id, $"{host}:7001", DataServerStatus.Alive, 100_000, 80_000, 10, DateTime.UtcNow);

    private static DataServerInfo DeadServer(string id, string host = "192.168.10.15") =>
        new(id, $"{host}:7001", DataServerStatus.Dead, 100_000, 0, 10, DateTime.UtcNow.AddSeconds(-30));

    private static ItemInfo Folder(string id, string path) =>
        new(id, path, Path.GetFileName(path.TrimEnd('/')), ItemKind.Folder, 0, "u-admin", 0, DateTime.UtcNow);

    private static ItemInfo FileItem(string id, string path, int version = 1) =>
        new(id, path, Path.GetFileName(path), ItemKind.File, 4096, "u-admin", version, DateTime.UtcNow);

    private static ChunkReplicationStatus MakeChunk(
        int index,
        string chunkId,
        ReplicationHealth health,
        int aliveCount,
        int target = 3,
        params string[] aliveNodes)
    {
        var replicas = new ValueList<ChunkReplicaInfo>();
        var nodes = aliveNodes.Length > 0
            ? aliveNodes
            : Enumerable.Range(1, aliveCount).Select(i => $"ds-{i}").ToArray();

        foreach (var node in nodes)
        {
            replicas.Add(new ChunkReplicaInfo(node, "192.168.10.11:7001", DataServerStatus.Alive, "192.168.10.11", "192.168.10.11", true));
        }

        if (aliveCount < target && health != ReplicationHealth.Unavailable)
        {
            replicas.Add(new ChunkReplicaInfo("ds-dead", "192.168.10.99:7001", DataServerStatus.Dead, "192.168.10.99", "192.168.10.99", true));
        }

        return new ChunkReplicationStatus(
            index,
            chunkId,
            4096,
            target,
            replicas.Count,
            aliveCount,
            aliveCount,
            health is ReplicationHealth.Healthy or ReplicationHealth.OverReplicated,
            health,
            replicas);
    }

    private static ReplicationStatusResponse MakeRepResponse(
        ItemInfo file,
        int version,
        params ChunkReplicationStatus[] chunks)
    {
        var healthy = chunks.Count(c => c.Status == ReplicationHealth.Healthy);
        var under = chunks.Count(c => c.Status == ReplicationHealth.UnderReplicated);
        var unavail = chunks.Count(c => c.Status == ReplicationHealth.Unavailable);
        var over = chunks.Count(c => c.Status == ReplicationHealth.OverReplicated);
        var overall = unavail > 0
            ? ReplicationHealth.Unavailable
            : under > 0
                ? ReplicationHealth.UnderReplicated
                : over > 0
                    ? ReplicationHealth.OverReplicated
                    : ReplicationHealth.Healthy;

        return new ReplicationStatusResponse(
            Guid.NewGuid().ToString("D"),
            file,
            version,
            3,
            false,
            overall,
            healthy,
            under,
            unavail,
            over,
            new ValueList<ChunkReplicationStatus>(chunks));
    }

    [Fact]
    public async Task UnderReplicated_DecreasesFrom3To1To0_UpdatesSessionRestoredProgressAndHealthyState()
    {
        var file = FileItem("i-1", "/projects/big.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([
                    AliveServer("ds-1", "192.168.10.11"),
                    AliveServer("ds-2", "192.168.10.12"),
                    AliveServer("ds-3", "192.168.10.13"),
                    AliveServer("ds-4", "192.168.10.14"),
                    DeadServer("ds-5", "192.168.10.15"),
                ]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 12288, "u-admin", DateTime.UtcNow, 3)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = step switch
                {
                    0 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(1, "c-2", ReplicationHealth.UnderReplicated, 1),
                        MakeChunk(2, "c-3", ReplicationHealth.UnderReplicated, 2),
                    },
                    1 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.UnderReplicated, 2),
                    },
                    _ => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.Healthy, 3),
                    }
                };
                return Task.FromResult(MakeRepResponse(file, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        // Snapshot 1: 3 under-replicated -> 0 restored, 0%
        await vm.LoadRepairProgressAsync();
        Assert.Equal(3, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.UnavailableChunksCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        Assert.Equal(3, vm.InitialAffectedCount);
        Assert.Equal(0.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);
        Assert.False(vm.IsHealthy);

        // Snapshot 2: 1 under-replicated -> 2 restored, 66.7%
        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(1, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.SessionRestoredCount);
        Assert.Equal(3, vm.InitialAffectedCount);
        Assert.InRange(vm.OverallProgressPercent, 66.0, 67.0);
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);

        // Snapshot 3: 0 under-replicated -> 3 restored, 100%, Healthy
        step = 2;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.UnavailableChunksCount);
        Assert.Equal(3, vm.SessionRestoredCount);
        Assert.Equal(3, vm.InitialAffectedCount);
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);
        Assert.True(vm.IsHealthy);
    }

    [Fact]
    public async Task DeduplicatesSameChunkId_AcrossMultipleFilesAndVersions()
    {
        var folder = Folder("d-1", "/projects");
        var fileA = FileItem("i-a", "/projects/a.bin", version: 2);
        var fileB = FileItem("i-b", "/projects/b.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path switch
            {
                "/" => [folder],
                "/projects" => [fileA, fileB],
                _ => []
            }),
            OnListVersions = (path, _) => Task.FromResult<IReadOnlyList<VersionInfo>>(path == "/projects/a.bin"
                ? [new(2, 4096, "u-admin", DateTime.UtcNow, 1), new(1, 4096, "u-admin", DateTime.UtcNow, 1)]
                : [new(1, 4096, "u-admin", DateTime.UtcNow, 1)]),
            OnGetReplicationStatus = (fileId, ver, _) =>
            {
                var targetFile = fileId == "i-a" ? fileA : fileB;
                // Same c-shared appears across fileA v1, fileA v2, and fileB v1
                var sharedHealth = step == 0 ? ReplicationHealth.UnderReplicated : ReplicationHealth.Healthy;
                var sharedAlive = step == 0 ? 2 : 3;
                var chunks = fileId == "i-a" && ver == 2
                    ? new[]
                    {
                        MakeChunk(0, "c-shared", sharedHealth, sharedAlive),
                        MakeChunk(1, "c-unique-a", ReplicationHealth.Healthy, 3),
                    }
                    : new[]
                    {
                        MakeChunk(0, "c-shared", sharedHealth, sharedAlive),
                    };
                return Task.FromResult(MakeRepResponse(targetFile, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.TotalUniqueChunksCount); // c-shared + c-unique-a
        Assert.Equal(1, vm.UnderReplicatedChunksCount); // NOT 3
        Assert.Equal(1, vm.InitialAffectedCount);
        var row = Assert.Single(vm.FilteredChunks);
        Assert.Equal("c-shared", row.ChunkId);
        Assert.Contains("v1", row.VersionDisplay);
        Assert.Contains("v2", row.VersionDisplay);

        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.SessionRestoredCount); // NOT 3
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);
    }

    [Fact]
    public async Task UnavailableChunks_AreNotCountedAsRestored_AndPreventHealthyState()
    {
        var file = FileItem("i-1", "/data.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), DeadServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 8192, "u-admin", DateTime.UtcNow, 2)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = step == 0
                    ? new[]
                    {
                        MakeChunk(0, "c-under", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(1, "c-drop", ReplicationHealth.UnderReplicated, 1),
                        MakeChunk(2, "c-unavail-init", ReplicationHealth.Unavailable, 0),
                    }
                    : new[]
                    {
                        MakeChunk(0, "c-under", ReplicationHealth.Healthy, 3),
                        // c-drop lost its last alive server and became Unavailable -> MUST NOT be counted as restored
                        MakeChunk(1, "c-drop", ReplicationHealth.Unavailable, 0),
                        MakeChunk(2, "c-unavail-init", ReplicationHealth.Unavailable, 0),
                    };
                return Task.FromResult(MakeRepResponse(file, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.UnavailableChunksCount);
        Assert.Equal(0, vm.SessionRestoredCount);

        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.UnavailableChunksCount);
        Assert.Equal(1, vm.SessionRestoredCount); // Only c-under was restored; c-drop became Unavailable
        Assert.NotEqual(RepairOverallState.Healthy, vm.State);
        Assert.False(vm.IsHealthy);
        Assert.True(vm.OverallProgressPercent < 100.0);
    }

    [Fact]
    public async Task UnderReplicatedToUnavailableToHealthy_UpdatesSessionRestoredAndProgressTo100Percent()
    {
        var file = FileItem("i-1", "/reconnect.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 8192, "u-admin", DateTime.UtcNow, 2)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = step switch
                {
                    0 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.UnderReplicated, 1),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                    },
                    1 => new[]
                    {
                        // c-1 drops to Unavailable; UnderReplicated becomes 0 -> _waveCompleted = true
                        MakeChunk(0, "c-1", ReplicationHealth.Unavailable, 0),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                    },
                    2 => new[]
                    {
                        // Dead DataServer returns, so c-1 transitions Unavailable -> Healthy
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                    },
                    _ => new[]
                    {
                        // New degradation wave starts cleanly with c-2 UnderReplicated
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.UnderReplicated, 2),
                    }
                };
                return Task.FromResult(MakeRepResponse(file, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        // Step 0: c-1 UnderReplicated -> 0%
        await vm.LoadRepairProgressAsync();
        Assert.Equal(1, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.UnavailableChunksCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        Assert.Equal(0.0, vm.OverallProgressPercent, 1);

        // Step 1: c-1 Unavailable -> MUST NOT count as restored, progress stays 0%, NOT Healthy
        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.UnavailableChunksCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        Assert.Equal(0.0, vm.OverallProgressPercent, 1);
        Assert.NotEqual(RepairOverallState.Healthy, vm.State);

        // Step 2: c-1 recovers to Healthy -> SessionRestored = 1, Progress = 100%, Healthy
        step = 2;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.UnavailableChunksCount);
        Assert.Equal(1, vm.SessionRestoredCount);
        Assert.Equal(1, vm.InitialAffectedCount);
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);

        // Step 3: New degradation wave starts cleanly without mixing previous wave
        step = 3;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(1, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.InitialAffectedCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        Assert.Equal(0.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);
    }

    [Fact]
    public async Task NewDegradationWave_AfterHealthy_CreatesFreshBaseline()
    {
        var file = FileItem("i-1", "/wave.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 16384, "u-admin", DateTime.UtcNow, 4)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = step switch
                {
                    // Wave 1: 3 chunks degraded -> 0
                    0 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(1, "c-2", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(2, "c-3", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(3, "c-4", ReplicationHealth.Healthy, 3),
                    },
                    1 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.Healthy, 3),
                        MakeChunk(3, "c-4", ReplicationHealth.Healthy, 3),
                    },
                    // Wave 2: 2 chunks degraded -> 1 restored -> 2 restored
                    2 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(3, "c-4", ReplicationHealth.UnderReplicated, 2),
                    },
                    3 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.Healthy, 3),
                        MakeChunk(3, "c-4", ReplicationHealth.UnderReplicated, 2),
                    },
                    _ => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.Healthy, 3),
                        MakeChunk(3, "c-4", ReplicationHealth.Healthy, 3),
                    }
                };
                return Task.FromResult(MakeRepResponse(file, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        // Wave 1 complete
        await vm.LoadRepairProgressAsync();
        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(3, vm.SessionRestoredCount);
        Assert.Equal(3, vm.InitialAffectedCount);
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);

        // Wave 2 starts -> baseline resets to 2, restored resets to 0, progress = 0%
        step = 2;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.InitialAffectedCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        Assert.Equal(0.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);

        // Wave 2 half done -> 1 / 2 = 50%
        step = 3;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(1, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.InitialAffectedCount);
        Assert.Equal(1, vm.SessionRestoredCount);
        Assert.Equal(50.0, vm.OverallProgressPercent, 1);

        // Wave 2 complete -> 2 / 2 = 100%
        step = 4;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.InitialAffectedCount);
        Assert.Equal(2, vm.SessionRestoredCount);
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);
    }

    [Fact]
    public async Task Forbidden_ForAuditor_SetsPermissionLimitedStateWithoutCrash()
    {
        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1")]))),
            OnListDir = (_, _) => Task.FromException<IReadOnlyList<ItemInfo>>(
                new DfsException(ErrorCode.Forbidden, "Only an Admin may access the root."))
        };

        using var vm = new RepairProgressViewModel(stub);
        await vm.LoadRepairProgressAsync();

        Assert.Equal(RepairOverallState.PermissionLimited, vm.State);
        Assert.True(vm.IsPermissionLimited);
        Assert.True(vm.HasPermissionLimitation);
        Assert.False(vm.HasError);
        Assert.Contains("Admin", vm.PermissionMessage);
    }

    [Fact]
    public async Task AutoRefreshPolling_DoesNotOverlapConcurrentPolls()
    {
        var activeCalls = 0;
        var maxConcurrent = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = async ct =>
            {
                var n = Interlocked.Increment(ref callCount);
                var current = Interlocked.Increment(ref activeCalls);
                maxConcurrent = Math.Max(maxConcurrent, current);
                try
                {
                    if (n == 1)
                    {
                        firstEntered.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct);
                    }
                    else if (n == 2)
                    {
                        // Simulate slow tick while timer fires multiple times at 15ms interval
                        await Task.Delay(120, ct);
                    }

                    return new ClusterStatusResponse("req", new ValueList<DataServerInfo>([AliveServer("ds-1")]));
                }
                finally
                {
                    Interlocked.Decrement(ref activeCalls);
                }
            },
            OnListDir = (_, _) => Task.FromResult<IReadOnlyList<ItemInfo>>([])
        };

        using var vm = new RepairProgressViewModel(stub, pollInterval: TimeSpan.FromMilliseconds(15));
        var activateTask = vm.ActivateAsync();
        await firstEntered.Task;

        // Trigger manual refresh while initial load is still in flight; should serialize, never overlap
        var refreshTask = vm.RefreshCommand.ExecuteAsync();
        releaseFirst.SetResult();
        await Task.WhenAll(activateTask, refreshTask);

        // Let the 15ms PeriodicTimer tick multiple times while slow poll #2 runs
        await Task.Delay(180);
        vm.Deactivate();

        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public async Task DeactivateAndDispose_CancelActivePollingImmediately()
    {
        var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = async ct =>
            {
                pollStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    cancelledSeen.TrySetResult();
                    throw;
                }

                return new ClusterStatusResponse("req", new ValueList<DataServerInfo>());
            }
        };

        var vm = new RepairProgressViewModel(stub, pollInterval: TimeSpan.FromMilliseconds(20));
        var activateTask = vm.ActivateAsync();
        await pollStarted.Task;

        vm.Deactivate();
        await cancelledSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await activateTask.WaitAsync(TimeSpan.FromSeconds(2));

        // Ensure no more calls happen after Deactivate + Dispose
        var callsAtDeactivate = stub.ClusterStatusCalls;
        vm.Dispose();
        await Task.Delay(80);
        Assert.Equal(callsAtDeactivate, stub.ClusterStatusCalls);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("unavailable")]
    [InlineData("notleader")]
    [InlineData("socket")]
    public async Task SdkFailures_TimeoutOrConnectionError_SetErrorStateWithoutCrashing(string kind)
    {
        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => kind switch
            {
                "timeout" => Task.FromException<ClusterStatusResponse>(new TimeoutException("Timed out")),
                "unavailable" => Task.FromException<ClusterStatusResponse>(new DfsException(ErrorCode.Unavailable, "Server down")),
                "notleader" => Task.FromException<ClusterStatusResponse>(new DfsException(ErrorCode.NotLeader, "Follower")),
                _ => Task.FromException<ClusterStatusResponse>(new SocketException((int)SocketError.ConnectionRefused))
            }
        };

        using var vm = new RepairProgressViewModel(stub);
        await vm.LoadRepairProgressAsync();

        Assert.Equal(RepairOverallState.Error, vm.State);
        Assert.True(vm.IsError);
        Assert.True(vm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorMessage));
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task DisposeDuringInFlightPoll_PreventsStaleUiUpdates()
    {
        var reachedHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = FileItem("i-1", "/stale.bin", version: 1);

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 4096, "u-admin", DateTime.UtcNow, 1)]),
            OnGetReplicationStatus = (_, ver, _) => Task.FromResult(MakeRepResponse(
                file, ver, MakeChunk(0, "c-stale", ReplicationHealth.UnderReplicated, 1)))
        };

        var vm = new RepairProgressViewModel(stub);
        var propertyChangesAfterDispose = new List<string?>();
        var disposed = false;

        vm.PropertyChanged += (_, e) =>
        {
            if (Volatile.Read(ref disposed))
            {
                propertyChangesAfterDispose.Add(e.PropertyName);
            }
        };

        vm.BeforeApplyUiStateAsync = async () =>
        {
            reachedHook.TrySetResult();
            await allowProceed.Task;
        };

        var loadTask = vm.LoadRepairProgressAsync();
        await reachedHook.Task;

        Volatile.Write(ref disposed, true);
        vm.Dispose();
        allowProceed.SetResult();
        await loadTask;

        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.False(vm.HasData);
        Assert.Empty(vm.FilteredChunks);
        Assert.Empty(propertyChangesAfterDispose);
    }

    [Fact]
    public async Task StalledWarning_RequiresMultiPollStagnation_ResetsOnProgress_AndIgnoresAliveServerCount()
    {
        Assert.True(RepairProgressViewModel.DefaultStallThresholdPolls >= 20);

        var file = FileItem("i-1", "/stalled.bin", version: 1);
        var aliveServerCount = 2; // Below ReplicationFactor (3), simulating DataServer restart
        var chunkAliveReplicas = 1;
        var chunkCount = 2;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>(Enumerable.Range(1, aliveServerCount).Select(i => AliveServer($"ds-{i}")).ToList()))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 8192, "u-admin", DateTime.UtcNow, chunkCount)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = new List<ChunkReplicationStatus>
                {
                    MakeChunk(0, "c-1", ReplicationHealth.UnderReplicated, chunkAliveReplicas)
                };
                if (chunkCount > 1)
                {
                    chunks.Add(MakeChunk(1, "c-2", ReplicationHealth.UnderReplicated, 2));
                }
                return Task.FromResult(MakeRepResponse(file, ver, chunks.ToArray()));
            }
        };

        using var vm = new RepairProgressViewModel(stub, stallThresholdPolls: 4);

        // Poll 1: even with AliveServers (2) < ReplicationFactor (3), must NOT immediately be Stalled
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);

        // Polls 2-4 (3 stagnant polls < threshold 4): still DegradedMonitoring
        await vm.LoadRepairProgressAsync();
        await vm.LoadRepairProgressAsync();
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);

        // Real progress (c-1 alive replicas increased 1 -> 2) resets stagnation counter!
        chunkAliveReplicas = 2;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);

        // Bring alive server count up to 4 and stagnate for 3 polls (< 4): still NOT Stalled because counter reset
        aliveServerCount = 4;
        await vm.LoadRepairProgressAsync();
        await vm.LoadRepairProgressAsync();
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);

        // 4th stagnant poll hits threshold -> Stalled (client inference, not claiming BE failed)
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.Stalled, vm.State);
        Assert.Contains("suy luận", vm.StatusMessage);
        Assert.DoesNotContain("CopyChunk thất bại", vm.StatusMessage);
    }

    [Fact]
    public async Task Progress_WithPreExistingUnavailableChunk_NeverReaches100PercentWhileUnavailableRemains()
    {
        var file = FileItem("i-1", "/mixed.bin", version: 1);
        var c1Health = ReplicationHealth.UnderReplicated;
        var c1Alive = 2;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), DeadServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 8192, "u-admin", DateTime.UtcNow, 2)]),
            OnGetReplicationStatus = (_, ver, _) => Task.FromResult(MakeRepResponse(
                file,
                ver,
                MakeChunk(0, "c-under", c1Health, c1Alive),
                MakeChunk(1, "c-unavail", ReplicationHealth.Unavailable, 0)))
        };

        using var vm = new RepairProgressViewModel(stub);

        // Poll 1: 1 UnderReplicated + 1 Unavailable -> 0%
        await vm.LoadRepairProgressAsync();
        Assert.Equal(1, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.UnavailableChunksCount);
        Assert.Equal(0.0, vm.OverallProgressPercent, 1);

        // Poll 2: c-under repaired to Healthy, c-unavail still Unavailable -> progress MUST stay < 100% and NOT Healthy
        c1Health = ReplicationHealth.Healthy;
        c1Alive = 3;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.UnavailableChunksCount);
        Assert.Equal(1, vm.SessionRestoredCount);
        Assert.True(vm.OverallProgressPercent < 100.0);
        Assert.Equal(50.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.DegradedMonitoring, vm.State);
        Assert.False(vm.IsHealthy);
    }

    [Fact]
    public async Task DeletedChunksMidWave_AreNotCountedAsRestored_AndDoNotBlock100PercentOrHealthy()
    {
        var fileA = FileItem("i-a", "/a.bin", version: 1);
        var fileB = FileItem("i-b", "/b.bin", version: 1);
        var scenario = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) =>
            {
                if (path != "/") return Task.FromResult<IReadOnlyList<ItemInfo>>([]);
                return Task.FromResult<IReadOnlyList<ItemInfo>>(scenario switch
                {
                    0 => [fileA, fileB],
                    1 => [fileA], // fileB deleted mid-wave
                    _ => []       // all degraded files deleted
                });
            },
            OnListVersions = (path, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 4096, "u-admin", DateTime.UtcNow, 1)]),
            OnGetReplicationStatus = (fileId, ver, _) =>
            {
                if (fileId == "i-a")
                {
                    var h = scenario == 0 ? ReplicationHealth.UnderReplicated : ReplicationHealth.Healthy;
                    var a = scenario == 0 ? 2 : 3;
                    return Task.FromResult(MakeRepResponse(fileA, ver,
                        MakeChunk(0, "c-a1", h, a),
                        MakeChunk(1, "c-a2", h, a)));
                }

                return Task.FromResult(MakeRepResponse(fileB, ver,
                    MakeChunk(0, "c-b1", ReplicationHealth.UnderReplicated, 2)));
            }
        };

        // Case 1: 3 degraded chunks -> 1 deleted (c-b1) + 2 repaired (c-a1, c-a2) -> Restored = 2, Baseline = 2, Progress = 100%
        using var vm = new RepairProgressViewModel(stub);
        await vm.LoadRepairProgressAsync();
        Assert.Equal(3, vm.UnderReplicatedChunksCount);
        Assert.Equal(3, vm.InitialAffectedCount);

        scenario = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.SessionRestoredCount); // c-b1 NOT counted as restored
        Assert.Equal(2, vm.InitialAffectedCount);
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);

        // Case 2: All degraded files deleted -> Restored = 0, Baseline = 0, Healthy & 100%
        scenario = 0;
        using var vmAllDeleted = new RepairProgressViewModel(stub);
        await vmAllDeleted.LoadRepairProgressAsync();
        Assert.Equal(3, vmAllDeleted.UnderReplicatedChunksCount);

        scenario = 2;
        await vmAllDeleted.LoadRepairProgressAsync();
        Assert.Equal(0, vmAllDeleted.UnderReplicatedChunksCount);
        Assert.Equal(0, vmAllDeleted.SessionRestoredCount);
        Assert.Equal(0, vmAllDeleted.InitialAffectedCount);
        Assert.Equal(100.0, vmAllDeleted.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vmAllDeleted.State);
    }

    [Fact]
    public async Task NewUnderReplicatedChunkMidWave_ExpandsBaselineAndIsNotPrematurelyRestored()
    {
        var file = FileItem("i-1", "/midwave.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 12288, "u-admin", DateTime.UtcNow, 3)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = step switch
                {
                    0 => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(1, "c-2", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(2, "c-3", ReplicationHealth.Healthy, 3),
                    },
                    1 => new[]
                    {
                        // c-1 repaired, c-2 still under-replicated, c-3 newly degraded mid-wave!
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(2, "c-3", ReplicationHealth.UnderReplicated, 2),
                    },
                    _ => new[]
                    {
                        MakeChunk(0, "c-1", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-2", ReplicationHealth.Healthy, 3),
                        MakeChunk(2, "c-3", ReplicationHealth.Healthy, 3),
                    }
                };
                return Task.FromResult(MakeRepResponse(file, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.UnderReplicatedChunksCount);
        Assert.Equal(2, vm.InitialAffectedCount);
        Assert.Equal(0, vm.SessionRestoredCount);

        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.UnderReplicatedChunksCount);
        Assert.Equal(3, vm.InitialAffectedCount);
        Assert.Equal(1, vm.SessionRestoredCount); // Only c-1 restored; c-3 is NOT prematurely restored
        Assert.InRange(vm.OverallProgressPercent, 33.0, 34.0);

        step = 2;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(3, vm.InitialAffectedCount);
        Assert.Equal(3, vm.SessionRestoredCount);
        Assert.Equal(100.0, vm.OverallProgressPercent, 1);
        Assert.Equal(RepairOverallState.Healthy, vm.State);
    }

    [Fact]
    public async Task UnderReplicatedToOverReplicatedToHealthy_KeepsKpiFiltersAndSessionIndependent()
    {
        var file = FileItem("i-1", "/over.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 4096, "u-admin", DateTime.UtcNow, 1)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunk = step switch
                {
                    0 => MakeChunk(0, "c-over", ReplicationHealth.UnderReplicated, 2, 3, "ds-1", "ds-2"),
                    1 => MakeChunk(0, "c-over", ReplicationHealth.OverReplicated, 4, 3, "ds-1", "ds-2", "ds-3", "ds-4"),
                    _ => MakeChunk(0, "c-over", ReplicationHealth.Healthy, 3, 3, "ds-1", "ds-2", "ds-4")
                };
                return Task.FromResult(MakeRepResponse(file, ver, chunk));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        // Step 0: UnderReplicated
        await vm.LoadRepairProgressAsync();
        Assert.Equal(1, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.OverReplicatedChunksCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        vm.FilterUnderReplicatedCommand.Execute(null);
        var underItem = Assert.Single(vm.FilteredChunks);
        Assert.False(underItem.IsRestoredInSession);
        Assert.Equal("UNDER-REPLICATED", underItem.HealthLabel);

        // Step 1: UnderReplicated -> OverReplicated (repaired + old node returned)
        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(1, vm.OverReplicatedChunksCount);
        Assert.Equal(1, vm.SessionRestoredCount);

        // Filter OverReplicated MUST still include the chunk and show actual OverReplicated health
        vm.FilterOverReplicatedCommand.Execute(null);
        var overItem = Assert.Single(vm.FilteredChunks);
        Assert.Equal(ReplicationHealth.OverReplicated, overItem.Health);
        Assert.Equal("OVER-REPLICATED", overItem.HealthLabel);
        Assert.True(overItem.IsRestoredInSession);

        // Filter Restored ALSO includes it
        vm.FilterRestoredCommand.Execute(null);
        Assert.Single(vm.FilteredChunks);

        // Step 2: OverReplicated -> Healthy (excess replica pruned)
        step = 2;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.OverReplicatedChunksCount);
        Assert.Equal(1, vm.SessionRestoredCount);

        vm.FilterOverReplicatedCommand.Execute(null);
        Assert.Empty(vm.FilteredChunks);

        vm.FilterRestoredCommand.Execute(null);
        var healthyItem = Assert.Single(vm.FilteredChunks);
        Assert.Equal(ReplicationHealth.Healthy, healthyItem.Health);
        Assert.Equal("HEALTHY", healthyItem.HealthLabel);
        Assert.True(healthyItem.IsRestoredInSession);
    }

    [Fact]
    public async Task Filters_AllStates_FilterChunksAccurately()
    {
        var file = FileItem("i-1", "/filters.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 16384, "u-admin", DateTime.UtcNow, 4)]),
            OnGetReplicationStatus = (_, ver, _) => Task.FromResult(MakeRepResponse(
                file,
                ver,
                MakeChunk(0, "c-restored", step == 0 ? ReplicationHealth.UnderReplicated : ReplicationHealth.Healthy, step == 0 ? 2 : 3),
                MakeChunk(1, "c-under", ReplicationHealth.UnderReplicated, 2),
                MakeChunk(2, "c-unavail", ReplicationHealth.Unavailable, 0),
                MakeChunk(3, "c-over", ReplicationHealth.OverReplicated, 4, 3, "ds-1", "ds-2", "ds-3", "ds-4")))
        };

        using var vm = new RepairProgressViewModel(stub);
        await vm.LoadRepairProgressAsync();
        step = 1;
        await vm.LoadRepairProgressAsync();

        vm.FilterAllCommand.Execute(null);
        Assert.Equal(4, vm.FilteredChunks.Count);

        vm.FilterUnderReplicatedCommand.Execute(null);
        Assert.Equal("c-under", Assert.Single(vm.FilteredChunks).ChunkId);

        vm.FilterUnavailableCommand.Execute(null);
        Assert.Equal("c-unavail", Assert.Single(vm.FilteredChunks).ChunkId);

        vm.FilterOverReplicatedCommand.Execute(null);
        Assert.Equal("c-over", Assert.Single(vm.FilteredChunks).ChunkId);

        vm.FilterRestoredCommand.Execute(null);
        Assert.Equal("c-restored", Assert.Single(vm.FilteredChunks).ChunkId);
    }

    [Fact]
    public async Task ErrorAndPermissionLimited_DoNotDuplicateBanners_ClearStaleData_AndRecoverCleanly()
    {
        var file = FileItem("i-1", "/recover.bin", version: 1);
        var mode = "degraded";

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ =>
            {
                if (mode == "error")
                    throw new DfsException(ErrorCode.Unavailable, "Cluster unreachable");
                return Task.FromResult(new ClusterStatusResponse(
                    "req",
                    new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3")])));
            },
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 4096, "u-admin", DateTime.UtcNow, 1)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                if (mode == "forbidden_rep")
                    throw new DfsException(ErrorCode.Forbidden, "Missing file.read permission.");
                var health = mode == "degraded" ? ReplicationHealth.UnderReplicated : ReplicationHealth.Healthy;
                var alive = mode == "degraded" ? 2 : 3;
                return Task.FromResult(MakeRepResponse(file, ver, MakeChunk(0, "c-1", health, alive)));
            }
        };

        using var vm = new RepairProgressViewModel(stub);

        // 1. Degraded snapshot populates data
        await vm.LoadRepairProgressAsync();
        Assert.True(vm.HasData);
        Assert.True(vm.ShowTopStatusBanner);
        Assert.True(vm.ShowDataContent);
        Assert.Equal(1, vm.UnderReplicatedChunksCount);

        // 2. Error state hides top status banner so ErrorMessage is not displayed twice
        mode = "error";
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.Error, vm.State);
        Assert.True(vm.HasError);
        Assert.False(vm.ShowTopStatusBanner);
        Assert.NotEqual(vm.ErrorMessage, vm.StatusMessage);

        // 3. Error -> Recovery restores normal status banner and clears error
        mode = "healthy";
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.Healthy, vm.State);
        Assert.False(vm.HasError);
        Assert.True(vm.ShowTopStatusBanner);
        Assert.True(vm.ShowDataContent);
        Assert.Equal("", vm.ErrorMessage);

        // 4. Forbidden from GetReplicationStatusAsync clears stale KPIs/chunks and hides data panels
        mode = "forbidden_rep";
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.PermissionLimited, vm.State);
        Assert.True(vm.HasPermissionLimitation);
        Assert.False(vm.ShowTopStatusBanner);
        Assert.False(vm.ShowDataContent);
        Assert.False(vm.HasData);
        Assert.Equal(0, vm.TotalUniqueChunksCount);
        Assert.Equal(0, vm.UnderReplicatedChunksCount);
        Assert.Equal(0, vm.SessionRestoredCount);
        Assert.Empty(vm.FilteredChunks);
        Assert.NotEqual(vm.PermissionMessage, vm.StatusMessage);

        // 5. Permission Limited -> Recovery restores KPIs, progress, and normal state
        mode = "healthy";
        await vm.LoadRepairProgressAsync();
        Assert.Equal(RepairOverallState.Healthy, vm.State);
        Assert.False(vm.HasPermissionLimitation);
        Assert.True(vm.ShowTopStatusBanner);
        Assert.True(vm.ShowDataContent);
        Assert.True(vm.HasData);
        Assert.Equal(1, vm.TotalUniqueChunksCount);
    }

    [Fact]
    public async Task MidCrawlNotFound_FromListDirListVersionsOrGetReplicationStatus_IsSkippedSafely()
    {
        var goneFolder = Folder("d-gone", "/gone");
        var goneVersionsFile = FileItem("i-gone-ver", "/gone-ver.bin", version: 1);
        var goneRepFile = FileItem("i-gone-rep", "/gone-rep.bin", version: 1);
        var liveFile = FileItem("i-live", "/live.bin", version: 1);

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3")]))),
            OnListDir = (path, _) => path switch
            {
                "/" => Task.FromResult<IReadOnlyList<ItemInfo>>([goneFolder, goneVersionsFile, goneRepFile, liveFile]),
                "/gone" => Task.FromException<IReadOnlyList<ItemInfo>>(new DfsException(ErrorCode.NotFound, "Folder deleted")),
                _ => Task.FromResult<IReadOnlyList<ItemInfo>>([])
            },
            OnListVersions = (path, _) => path == "/gone-ver.bin"
                ? Task.FromException<IReadOnlyList<VersionInfo>>(new DfsException(ErrorCode.NotFound, "File deleted"))
                : Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 4096, "u-admin", DateTime.UtcNow, 1)]),
            OnGetReplicationStatus = (fileId, ver, _) => fileId == "i-gone-rep"
                ? Task.FromException<ReplicationStatusResponse>(new DfsException(ErrorCode.NotFound, "Version pruned"))
                : Task.FromResult(MakeRepResponse(liveFile, ver, MakeChunk(0, "c-live", ReplicationHealth.Healthy, 3)))
        };

        using var vm = new RepairProgressViewModel(stub);
        await vm.LoadRepairProgressAsync();

        Assert.Equal(RepairOverallState.Healthy, vm.State);
        Assert.False(vm.HasError);
        Assert.Equal(1, vm.TotalUniqueChunksCount);
    }

    [Fact]
    public async Task AdminShellViewModel_NavigateRepairCommand_ActivatesAndDeactivatesCleanly()
    {
        var fake = new FakeDfsClient();
        await fake.LoginAsync("demo", "demo");

        using var shell = new AdminShellViewModel(fake, new UserRef("u-demo", "demo"), () => { });

        shell.NavigateRepairCommand.Execute(null);
        await Task.Delay(50);

        Assert.Same(shell.RepairProgressVm, shell.CurrentPage);
        Assert.Equal("repair", shell.ActiveSection);
        Assert.Equal("#7C3AED", shell.RepairButtonBackground);
        Assert.True(shell.RepairProgressVm.IsHealthy);
        Assert.Equal(1, shell.RepairProgressVm.TotalUniqueChunksCount);

        shell.NavigateClusterCommand.Execute(null);
        Assert.Same(shell.ClusterStatusVm, shell.CurrentPage);
        Assert.Equal("cluster", shell.ActiveSection);
    }

    [Fact]
    public async Task AdminShellViewModel_QuickLinkNavigationAndLogout_StopPollingCleanly()
    {
        var loggedOut = false;
        var pollCount = 0;
        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ =>
            {
                Interlocked.Increment(ref pollCount);
                return Task.FromResult(new ClusterStatusResponse(
                    "req",
                    new ValueList<DataServerInfo>([AliveServer("ds-1"), DeadServer("ds-2")])));
            },
            OnListDir = (_, _) => Task.FromResult<IReadOnlyList<ItemInfo>>([])
        };

        using var shell = new AdminShellViewModel(stub, new UserRef("u-demo", "demo"), () => loggedOut = true);

        // Open via ClusterStatus quick link
        shell.ClusterStatusVm.OpenRepairProgressCommand.Execute(null);
        await Task.Delay(60);

        Assert.Same(shell.RepairProgressVm, shell.CurrentPage);
        Assert.Equal("repair", shell.ActiveSection);
        Assert.Equal("#7C3AED", shell.RepairButtonBackground);

        // Logout while RepairProgress is active stops polling
        shell.LogoutCommand.Execute(null);
        Assert.True(loggedOut);
        var countAtLogout = Volatile.Read(ref pollCount);
        await Task.Delay(80);
        Assert.Equal(countAtLogout, Volatile.Read(ref pollCount));
    }

    [Fact]
    public async Task EverythingFilter_IncludesHealthyAndTrackedChunksWithoutDuplicates_AndOpensFileReplicationDetails()
    {
        var file = FileItem("i-rep-1", "/home/nguyen/demo.bin", version: 1);
        var step = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = _ => Task.FromResult(new ClusterStatusResponse(
                "req",
                new ValueList<DataServerInfo>([AliveServer("ds-1"), AliveServer("ds-2"), AliveServer("ds-3"), AliveServer("ds-4")]))),
            OnListDir = (path, _) => Task.FromResult<IReadOnlyList<ItemInfo>>(path == "/" ? [file] : []),
            OnListVersions = (_, _) => Task.FromResult<IReadOnlyList<VersionInfo>>([new(1, 8192, "u-nguyen", DateTime.UtcNow, 2)]),
            OnGetReplicationStatus = (_, ver, _) =>
            {
                var chunks = step == 0
                    ? new[]
                    {
                        MakeChunk(0, "c-under", ReplicationHealth.UnderReplicated, 2),
                        MakeChunk(1, "c-healthy", ReplicationHealth.Healthy, 3),
                    }
                    : new[]
                    {
                        MakeChunk(0, "c-under", ReplicationHealth.Healthy, 3),
                        MakeChunk(1, "c-healthy", ReplicationHealth.Healthy, 3),
                    };
                return Task.FromResult(MakeRepResponse(file, ver, chunks));
            }
        };

        using var vm = new RepairProgressViewModel(stub, initialFilterMode: RepairFilterMode.Everything);

        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.FilteredChunks.Count);
        Assert.Contains(vm.FilteredChunks, c => c.ChunkId == "c-under" && c.Health == ReplicationHealth.UnderReplicated);
        Assert.Contains(vm.FilteredChunks, c => c.ChunkId == "c-healthy" && c.Health == ReplicationHealth.Healthy);
        Assert.All(vm.FilteredChunks, c =>
        {
            Assert.True(c.CanInspectFileReplication);
            Assert.Equal("i-rep-1", c.PrimaryFileId);
            Assert.Equal(1, c.PrimaryVersion);
        });

        step = 1;
        await vm.LoadRepairProgressAsync();
        Assert.Equal(2, vm.FilteredChunks.Count);
        Assert.Single(vm.FilteredChunks, c => c.ChunkId == "c-under" && c.IsRestoredInSession);

        var targetRow = vm.FilteredChunks[0];
        vm.OpenChunkReplicationDetailsCommand.Execute(targetRow);
        Assert.True(vm.IsReplicationStatusDialogOpen);
        Assert.NotNull(vm.SelectedReplicationStatusVm);
        Assert.Equal("i-rep-1", vm.SelectedReplicationStatusVm!.FileId);

        vm.CloseReplicationDetailsCommand.Execute(null);
        Assert.False(vm.IsReplicationStatusDialogOpen);
        Assert.Null(vm.SelectedReplicationStatusVm);
    }

    [Fact]
    public void DefaultAutoRefreshInterval_IsFiveSeconds_AndFormatsToggleText()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), RepairProgressViewModel.DefaultAutoRefreshInterval);

        using var defaultVm = new RepairProgressViewModel(new StubRepairClient());
        Assert.Equal("Tự động làm mới (5s)", defaultVm.AutoRefreshToggleText);
        Assert.Equal("Đang bật (5s)", defaultVm.AutoRefreshStatusText);

        using var customVm = new RepairProgressViewModel(new StubRepairClient(), pollInterval: TimeSpan.FromSeconds(8));
        Assert.Equal("Tự động làm mới (8s)", customVm.AutoRefreshToggleText);
        Assert.Equal("Đang bật (8s)", customVm.AutoRefreshStatusText);
    }

    [Fact]
    public async Task AutoRefreshPolling_WaitsAfterSlowCycleCompletes()
    {
        var timestamps = new List<long>();
        var callCount = 0;

        var stub = new StubRepairClient
        {
            OnClusterStatusDetails = async ct =>
            {
                var n = Interlocked.Increment(ref callCount);
                lock (timestamps)
                {
                    timestamps.Add(Environment.TickCount64);
                }

                if (n == 1)
                {
                    return new ClusterStatusResponse("req", new ValueList<DataServerInfo>([AliveServer("ds-1")]));
                }

                // Slow cycle exceeds 60ms poll interval; next tick should still wait ~60ms AFTER completion.
                await Task.Delay(110, ct);
                return new ClusterStatusResponse("req", new ValueList<DataServerInfo>([AliveServer("ds-1")]));
            },
            OnListDir = (_, _) => Task.FromResult<IReadOnlyList<ItemInfo>>([])
        };

        using var vm = new RepairProgressViewModel(stub, pollInterval: TimeSpan.FromMilliseconds(60));
        await vm.ActivateAsync();

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            lock (timestamps)
            {
                if (timestamps.Count >= 3) break;
            }
            await Task.Delay(15);
        }

        vm.Deactivate();

        lock (timestamps)
        {
            Assert.True(timestamps.Count >= 3, $"Expected at least 3 polls, saw {timestamps.Count}");
            var gapAfterSlowPollMs = timestamps[2] - timestamps[1];
            Assert.True(gapAfterSlowPollMs >= 145, $"Expected poll #3 to wait after 110ms poll #2 + 60ms delay, but gap was {gapAfterSlowPollMs}ms.");
        }
    }

    private sealed class StubRepairClient : IDfsClient
    {
        public int ClusterStatusCalls { get; private set; }

        public Func<CancellationToken, Task<ClusterStatusResponse>>? OnClusterStatusDetails { get; init; }
        public Func<string, CancellationToken, Task<IReadOnlyList<ItemInfo>>>? OnListDir { get; init; }
        public Func<string, CancellationToken, Task<IReadOnlyList<VersionInfo>>>? OnListVersions { get; init; }
        public Func<string, int, CancellationToken, Task<ReplicationStatusResponse>>? OnGetReplicationStatus { get; init; }

        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken cancellationToken = default)
        {
            ClusterStatusCalls++;
            return OnClusterStatusDetails is not null
                ? OnClusterStatusDetails(cancellationToken)
                : throw new NotSupportedException();
        }

        public async Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken cancellationToken = default)
            => (await ClusterStatusDetailsAsync(cancellationToken)).DataServers;

        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken cancellationToken = default)
            => OnListDir is not null ? OnListDir(path, cancellationToken) : throw new NotSupportedException();

        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken cancellationToken = default)
            => OnListVersions is not null ? OnListVersions(path, cancellationToken) : throw new NotSupportedException();

        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken cancellationToken = default)
            => OnGetReplicationStatus is not null ? OnGetReplicationStatus(fileId, version, cancellationToken) : throw new NotSupportedException();

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> StatAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteItemAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<OrganizationInfo> CreateOrganizationAsync(string name, string slug, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OrganizationInfo>>([]);
    public Task DeleteOrganizationAsync(string organizationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task SetOrganizationMemberAsync(string organizationId, string userId, bool member, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeGrantAsync(string grantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
