using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.Models;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Fakes;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Xunit;

namespace Dfs.Tests.Client;

public sealed class ReplicationStatusViewModelTests
{
    private static ItemInfo SampleFile(string id = "i-file-1", string path = "/projects/dfs/big.zip", string name = "big.zip", long size = 12_582_912, int version = 3) =>
        new(id, path, name, ItemKind.File, size, "u-1", version, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));

    private static ReplicationStatusResponse BuildResponse(
        ReplicationHealth overall = ReplicationHealth.UnderReplicated,
        int healthy = 1,
        int under = 1,
        int unavailable = 0,
        int over = 0,
        params ChunkReplicationStatus[] chunks)
    {
        return new ReplicationStatusResponse(
            Guid.NewGuid().ToString("D"),
            SampleFile(),
            3,
            3,
            false,
            overall,
            healthy,
            under,
            unavailable,
            over,
            new ValueList<ChunkReplicationStatus>(chunks));
    }

    [Fact]
    public async Task LoadAsync_Success_PopulatesHeaderOverallHealthSummaryAndChunks()
    {
        var fake = new FakeDfsClient();
        await fake.LoginAsync("demo", "demo");

        var vm = new ReplicationStatusViewModel(
            fake,
            "i-readme",
            "/projects/dfs/readme.txt",
            "readme.txt",
            onClose: () => { });

        await vm.LoadAsync();

        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.True(vm.HasData);
        Assert.Equal("v1", vm.VersionText);
        Assert.Equal(3, vm.ReplicationFactor);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
        Assert.Equal(1, vm.HealthyChunks);
        Assert.Equal(0, vm.UnderReplicatedChunks);
        Assert.Equal(0, vm.UnavailableChunks);
        Assert.Equal(0, vm.OverReplicatedChunks);
        var chunk = Assert.Single(vm.FilteredChunks);
        Assert.Equal("3 / 3", chunk.ReplicaCountText);
        Assert.Equal("3 host", chunk.DistinctHostsText);
        Assert.True(chunk.PlacementSatisfied);
        Assert.Equal("HEALTHY", chunk.HealthLabel);
    }

    [Fact]
    public async Task LoadAsync_InFlight_SetsLoadingStateAndDeduplicatesConcurrentCalls()
    {
        var tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, ct) =>
        {
            Interlocked.Increment(ref callCount);
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var firstLoad = vm.LoadAsync();
        Assert.True(vm.IsLoading);
        Assert.False(vm.RefreshCommand.CanExecute(null));

        var duplicateLoad = vm.LoadAsync();
        await vm.RefreshCommand.ExecuteAsync();
        Assert.Equal(1, callCount);

        tcs.SetResult(BuildResponse(
            ReplicationHealth.Healthy, 1, 0, 0, 0,
            new ChunkReplicationStatus(0, "c-0", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy,
                new ValueList<ChunkReplicaInfo>([new("ds-1", "192.168.1.1:7001", DataServerStatus.Alive, "192.168.1.1", "192.168.1.1", true)]))));

        await Task.WhenAll(firstLoad, duplicateLoad);
        Assert.False(vm.IsLoading);
        Assert.True(vm.HasData);
    }

    [Fact]
    public async Task RefreshCommand_UpdatesDataAndClearsStaleDataOnFailure()
    {
        var callIndex = 0;
        var fake = new FakeDfsClient((_, _) =>
        {
            callIndex++;
            if (callIndex == 1)
            {
                return BuildResponse(
                    ReplicationHealth.Healthy, 1, 0, 0, 0,
                    new ChunkReplicationStatus(0, "c-0", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy,
                        new ValueList<ChunkReplicaInfo>([new("ds-1", "192.168.1.1:7001", DataServerStatus.Alive, "192.168.1.1", "192.168.1.1", true)])));
            }
            if (callIndex == 2)
            {
                return BuildResponse(
                    ReplicationHealth.UnderReplicated, 0, 1, 0, 0,
                    new ChunkReplicationStatus(0, "c-0", 1024, 3, 3, 2, 2, false, ReplicationHealth.UnderReplicated,
                        new ValueList<ChunkReplicaInfo>([new("ds-1", "192.168.1.1:7001", DataServerStatus.Alive, "192.168.1.1", "192.168.1.1", true)])));
            }
            throw new DfsException(ErrorCode.Unavailable, "Metadata server down");
        });
        await fake.LoginAsync("demo", "demo");

        var vm = new ReplicationStatusViewModel(fake, "i-1", "/a.bin", "a.bin", () => { });
        await vm.LoadAsync();
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);

        await vm.RefreshCommand.ExecuteAsync();
        Assert.Equal("UNDER-REPLICATED", vm.OverallHealthLabel);
        Assert.Single(vm.FilteredChunks);

        // Third call fails: stale data must be cleared and error shown
        await vm.RefreshCommand.ExecuteAsync();
        Assert.False(vm.HasData);
        Assert.Empty(vm.FilteredChunks);
        Assert.True(vm.HasError);
        Assert.Contains("Metadata Server", vm.ErrorMessage);
    }

    [Fact]
    public async Task CloseCommand_CancelsInFlightRequestWithoutShowingError()
    {
        var cancelled = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new InterceptingClient(new FakeDfsClient(), async (_, _, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
            return BuildResponse();
        });

        var closed = false;
        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => closed = true);

        var loadTask = vm.LoadAsync();
        await started.Task;

        vm.CloseCommand.Execute(null);
        await loadTask;

        Assert.True(closed);
        Assert.True(cancelled);
        Assert.False(vm.HasError);
        Assert.False(vm.IsLoading);
    }

    [Theory]
    [InlineData(ReplicationHealth.Healthy, "HEALTHY")]
    [InlineData(ReplicationHealth.UnderReplicated, "UNDER-REPLICATED")]
    [InlineData(ReplicationHealth.Unavailable, "UNAVAILABLE")]
    [InlineData(ReplicationHealth.OverReplicated, "OVER-REPLICATED")]
    public async Task LoadAsync_DisplaysBackendOverallHealth(ReplicationHealth health, string expectedLabel)
    {
        var fake = new FakeDfsClient((_, _) => BuildResponse(health));
        await fake.LoginAsync("demo", "demo");

        var vm = new ReplicationStatusViewModel(fake, "i-1", "/a.bin", "a.bin", () => { });
        await vm.LoadAsync();

        Assert.Equal(expectedLabel, vm.OverallHealthLabel);
    }

    [Fact]
    public async Task Filters_AllHealthyMissingReplicas_FilterChunksCorrectly()
    {
        var fake = new FakeDfsClient((_, _) => BuildResponse(
            ReplicationHealth.Unavailable,
            healthy: 1, under: 1, unavailable: 1, over: 0,
            new ChunkReplicationStatus(0, "c-healthy", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>()),
            new ChunkReplicationStatus(1, "c-under", 1024, 3, 3, 2, 2, false, ReplicationHealth.UnderReplicated, new ValueList<ChunkReplicaInfo>()),
            new ChunkReplicationStatus(2, "c-unavail", 1024, 3, 1, 0, 0, false, ReplicationHealth.Unavailable, new ValueList<ChunkReplicaInfo>())));
        await fake.LoginAsync("demo", "demo");

        var vm = new ReplicationStatusViewModel(fake, "i-1", "/a.bin", "a.bin", () => { });
        await vm.LoadAsync();

        Assert.Equal(3, vm.FilteredChunks.Count);

        vm.FilterHealthyCommand.Execute(null);
        var healthy = Assert.Single(vm.FilteredChunks);
        Assert.Equal("c-healthy", healthy.ChunkId);

        vm.FilterMissingReplicasCommand.Execute(null);
        Assert.Equal(2, vm.FilteredChunks.Count);
        Assert.Contains(vm.FilteredChunks, c => c.ChunkId == "c-under");
        Assert.Contains(vm.FilteredChunks, c => c.ChunkId == "c-unavail");

        vm.FilterAllCommand.Execute(null);
        Assert.Equal(3, vm.FilteredChunks.Count);
    }

    [Fact]
    public async Task Replicas_DistinguishesAliveDeadAndUnregisteredAndPlacement()
    {
        var fake = new FakeDfsClient((_, _) => BuildResponse(
            ReplicationHealth.UnderReplicated,
            healthy: 0, under: 1, unavailable: 0, over: 0,
            new ChunkReplicationStatus(
                0,
                "c-0",
                4096,
                3,
                3,
                1,
                1,
                PlacementSatisfied: false,
                ReplicationHealth.UnderReplicated,
                new ValueList<ChunkReplicaInfo>(
                [
                    new("ds-1", "192.168.10.11:7001", DataServerStatus.Alive, "192.168.10.11", "192.168.10.11", ServerRegistered: true),
                    new("ds-2", "192.168.10.12:7001", DataServerStatus.Dead, "192.168.10.12", "192.168.10.12", ServerRegistered: true),
                    new("ds-gone", null, null, null, null, ServerRegistered: false),
                ]))));
        await fake.LoginAsync("demo", "demo");

        var vm = new ReplicationStatusViewModel(fake, "i-1", "/a.bin", "a.bin", () => { });
        await vm.LoadAsync();

        var chunk = Assert.Single(vm.FilteredChunks);
        Assert.False(chunk.PlacementSatisfied);
        Assert.Equal("Chưa đạt placement", chunk.PlacementText);
        Assert.Equal(3, chunk.Replicas.Count);

        var alive = chunk.Replicas[0];
        Assert.True(alive.IsAlive);
        Assert.False(alive.IsDead);
        Assert.False(alive.IsUnregistered);
        Assert.Equal("ALIVE", alive.StatusLabel);

        var dead = chunk.Replicas[1];
        Assert.False(dead.IsAlive);
        Assert.True(dead.IsDead);
        Assert.False(dead.IsUnregistered);
        Assert.Equal("DEAD", dead.StatusLabel);

        var unregistered = chunk.Replicas[2];
        Assert.False(unregistered.IsAlive);
        Assert.False(unregistered.IsDead);
        Assert.True(unregistered.IsUnregistered);
        Assert.Equal("UNREGISTERED", unregistered.StatusLabel);
        Assert.Equal("(Chưa đăng ký)", unregistered.AddressText);
        Assert.Equal("-", unregistered.HostText);
    }

    [Theory]
    [InlineData(ErrorCode.Unauthorized, "hết hạn")]
    [InlineData(ErrorCode.Forbidden, "không có quyền")]
    [InlineData(ErrorCode.NotFound, "không còn tồn tại")]
    [InlineData(ErrorCode.BadRequest, "không hợp lệ")]
    [InlineData(ErrorCode.Unavailable, "Metadata Server")]
    [InlineData(ErrorCode.NotLeader, "Leader")]
    public async Task LoadAsync_MapsDfsExceptionsToFriendlyMessagesWithoutRawDetails(ErrorCode code, string expectedPhrase)
    {
        var fake = new FakeDfsClient((_, _) => throw new DfsException(code, "RAW_INTERNAL_DETAIL_XYZ"));
        await fake.LoginAsync("demo", "demo");

        var vm = new ReplicationStatusViewModel(fake, "i-1", "/a.bin", "a.bin", () => { });
        await vm.LoadAsync();

        Assert.True(vm.HasError);
        Assert.Contains(expectedPhrase, vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RAW_INTERNAL_DETAIL_XYZ", vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileBrowserViewModel_DisallowsFolderAndOpensDialogForFile()
    {
        var fake = new FakeDfsClient();
        await fake.LoginAsync("demo", "demo");
        var browser = new FileBrowserViewModel(fake);

        var folderItem = new UiFileItem(new ItemInfo("i-folder", "/docs", "docs", ItemKind.Folder, 0, "u-1", 0, DateTime.UtcNow));
        browser.SelectedItem = folderItem;
        Assert.False(browser.CanOpenReplicationStatus);
        browser.OpenReplicationStatusDialogCommand.Execute(folderItem);
        Assert.False(browser.IsReplicationStatusDialogOpen);
        Assert.Null(browser.ReplicationStatusVm);

        var fileItem = new UiFileItem(new ItemInfo("i-readme", "/projects/dfs/readme.txt", "readme.txt", ItemKind.File, 128, "u-1", 1, DateTime.UtcNow));
        browser.SelectedItem = fileItem;
        Assert.True(browser.CanOpenReplicationStatus);
        browser.OpenReplicationStatusDialogCommand.Execute(fileItem);

        Assert.True(browser.IsReplicationStatusDialogOpen);
        Assert.NotNull(browser.ReplicationStatusVm);
        Assert.Equal("i-readme", browser.ReplicationStatusVm!.FileId);

        browser.CloseReplicationStatusDialogCommand.Execute(null);
        Assert.False(browser.IsReplicationStatusDialogOpen);
        Assert.Null(browser.ReplicationStatusVm);

        // Idempotent close should not throw or fail
        browser.CloseReplicationStatusDialogCommand.Execute(null);
        Assert.False(browser.IsReplicationStatusDialogOpen);
        Assert.Null(browser.ReplicationStatusVm);
    }

    [Fact]
    public async Task LoadAsync_SynchronousClientResult_ResetsLoadingAndActiveTask()
    {
        var callCount = 0;
        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            var count = Interlocked.Increment(ref callCount);
            return Task.FromResult(BuildResponse(
                count == 1 ? ReplicationHealth.Healthy : ReplicationHealth.OverReplicated,
                healthy: 1, under: 0, unavailable: 0, over: count == 1 ? 0 : 1));
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        await vm.LoadAsync();
        Assert.Equal(1, callCount);
        Assert.False(vm.IsLoading);
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.True(vm.HasData);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
        Assert.DoesNotContain("FR-24", vm.ContextNoteText, StringComparison.OrdinalIgnoreCase);

        // Subsequent LoadAsync must trigger a new request (proving _activeLoadTask was reset)
        await vm.LoadAsync();
        Assert.Equal(2, callCount);
        Assert.False(vm.IsLoading);
        Assert.Equal("OVER-REPLICATED", vm.OverallHealthLabel);
    }

    [Fact]
    public async Task LoadAsync_ConsecutiveLoads_SequentialAndConcurrent_WorkAndResetState()
    {
        var callCount = 0;
        var firstTcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            return n == 1 ? firstTcs.Task : secondTcs.Task;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var load1 = vm.LoadAsync();
        var load1Duplicate = vm.LoadAsync();
        Assert.Same(load1, load1Duplicate);
        Assert.True(vm.IsLoading);
        Assert.Equal(1, callCount);

        firstTcs.SetResult(BuildResponse(ReplicationHealth.Healthy, 1, 0, 0, 0));
        await Task.WhenAll(load1, load1Duplicate);

        Assert.False(vm.IsLoading);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);

        // Second sequential load starts a fresh request
        var load2 = vm.LoadAsync();
        Assert.NotSame(load1, load2);
        Assert.True(vm.IsLoading);
        Assert.Equal(2, callCount);

        secondTcs.SetResult(BuildResponse(ReplicationHealth.UnderReplicated, 0, 1, 0, 0));
        await load2;

        Assert.False(vm.IsLoading);
        Assert.Equal("UNDER-REPLICATED", vm.OverallHealthLabel);
    }

    [Fact]
    public async Task CancelPendingLoad_WhileLoading_ResetsLoadingAndAllowsNewLoad()
    {
        var callCount = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), async (_, _, ct) =>
        {
            var n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                firstStarted.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return BuildResponse();
            }

            return await secondTcs.Task;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var load1 = vm.LoadAsync();
        await firstStarted.Task;
        Assert.True(vm.IsLoading);

        vm.CancelPendingLoad();
        await load1;

        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.True(vm.RefreshCommand.CanExecute(null));

        var load2 = vm.LoadAsync();
        Assert.Equal(2, callCount);
        Assert.True(vm.IsLoading);
        secondTcs.SetResult(BuildResponse(ReplicationHealth.Healthy, 1, 0, 0, 0));
        await load2;

        Assert.False(vm.IsLoading);
        Assert.True(vm.HasData);
    }

    [Fact]
    public async Task Dispose_WhileLoading_CancelsAndResetsLoadingAndIgnoresFutureLoads()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var stub = new InterceptingClient(new FakeDfsClient(), async (_, _, ct) =>
        {
            Interlocked.Increment(ref callCount);
            started.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return BuildResponse();
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var loadTask = vm.LoadAsync();
        await started.Task;
        Assert.True(vm.IsLoading);

        vm.Dispose();
        await loadTask;

        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);

        await vm.LoadAsync();
        Assert.Equal(1, callCount);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task StaleRequestCompletingAfterNewRequest_DoesNotOverwriteStateOrResetLoading()
    {
        var callCount = 0;
        var req1Tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var req2Tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            // Intentionally ignore CancellationToken on req1 to simulate an old request completing late
            return n == 1 ? req1Tcs.Task : req2Tcs.Task;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var req1 = vm.LoadAsync();
        Assert.True(vm.IsLoading);

        // Cancel req1 and immediately start req2 before req1 finishes
        vm.CancelPendingLoad();
        var req2 = vm.LoadAsync();
        Assert.Equal(2, callCount);
        Assert.True(vm.IsLoading);

        // Case A: req2 completes first with Healthy, then stale req1 fails/returns Unavailable
        req2Tcs.SetResult(BuildResponse(ReplicationHealth.Healthy, 1, 0, 0, 0));
        await req2;
        Assert.False(vm.IsLoading);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);

        req1Tcs.SetResult(BuildResponse(ReplicationHealth.Unavailable, 0, 0, 1, 0));
        await req1;

        // Stale req1 must NOT overwrite req2's result or error state
        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.True(vm.HasData);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
    }

    [Fact]
    public async Task StaleRequestCompletingWhileNewRequestInFlight_DoesNotClearLoadingState()
    {
        var callCount = 0;
        var req1Tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var req2Tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var req3Tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            return n switch
            {
                1 => req1Tcs.Task,
                2 => req2Tcs.Task,
                _ => req3Tcs.Task
            };
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var req1 = vm.LoadAsync();
        vm.CancelPendingLoad();
        var req2 = vm.LoadAsync();
        Assert.True(vm.IsLoading);

        // Stale req1 fails while req2 is still in flight
        req1Tcs.SetException(new DfsException(ErrorCode.Unavailable, "stale failure"));
        await req1;

        // req2 is still active: IsLoading must remain true, no error, and concurrent LoadAsync must still return req2
        Assert.True(vm.IsLoading);
        Assert.False(vm.HasError);
        var dedup = vm.LoadAsync();
        Assert.Same(req2, dedup);
        Assert.Equal(2, callCount);

        // Complete req2
        req2Tcs.SetResult(BuildResponse(ReplicationHealth.Healthy, 1, 0, 0, 0));
        await req2;

        Assert.False(vm.IsLoading);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);

        // New load after req2 completes must start req3 (proving _activeLoadTask was reset)
        var req3 = vm.LoadAsync();
        Assert.Equal(3, callCount);
        req3Tcs.SetResult(BuildResponse(ReplicationHealth.OverReplicated, 0, 0, 0, 1));
        await req3;
        Assert.False(vm.IsLoading);
        Assert.Equal("OVER-REPLICATED", vm.OverallHealthLabel);
    }

    [Fact]
    public async Task RequestAReceivesResult_SupersededByRequestBBeforeApplyingSnapshot_DoesNotOverwriteB()
    {
        var callCount = 0;
        var reqAReceivedResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReqAContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                return Task.FromResult(BuildResponse(
                    ReplicationHealth.Unavailable,
                    healthy: 0, under: 0, unavailable: 1, over: 0,
                    new ChunkReplicationStatus(0, "c-stale", 512, 3, 1, 0, 0, false, ReplicationHealth.Unavailable, new ValueList<ChunkReplicaInfo>())));
            }

            return Task.FromResult(BuildResponse(
                ReplicationHealth.Healthy,
                healthy: 2, under: 0, unavailable: 0, over: 0,
                new ChunkReplicationStatus(0, "c-fresh-0", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>()),
                new ChunkReplicationStatus(1, "c-fresh-1", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>())));
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });
        vm.BeforeApplyUiStateAsync = async () =>
        {
            vm.BeforeApplyUiStateAsync = null;
            reqAReceivedResult.SetResult();
            await allowReqAContinue.Task;
        };

        var reqA = vm.LoadAsync();
        await reqAReceivedResult.Task;

        // Cancel A and immediately start B before A can apply its snapshot
        vm.CancelPendingLoad();
        var reqB = vm.LoadAsync();
        await reqB;

        Assert.Equal(2, callCount);
        Assert.True(vm.HasData);
        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
        Assert.Equal(2, vm.FilteredChunks.Count);

        // Now allow A to continue after receiving its result
        allowReqAContinue.SetResult();
        await reqA;

        // B's snapshot, error state, and loading state must remain intact
        Assert.True(vm.HasData);
        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
        Assert.Equal(2, vm.FilteredChunks.Count);
        Assert.Equal("c-fresh-0", vm.FilteredChunks[0].ChunkId);
    }

    [Fact]
    public async Task RequestAFails_SupersededByRequestBBeforeApplyingError_DoesNotClearBSnapshotOrSetError()
    {
        var callCount = 0;
        var reqAFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReqAContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                return Task.FromException<ReplicationStatusResponse>(new DfsException(ErrorCode.Unavailable, "stale down"));
            }

            return Task.FromResult(BuildResponse(
                ReplicationHealth.Healthy,
                healthy: 1, under: 0, unavailable: 0, over: 0,
                new ChunkReplicationStatus(0, "c-fresh", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>())));
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });
        vm.BeforeApplyUiStateAsync = async () =>
        {
            vm.BeforeApplyUiStateAsync = null;
            reqAFailed.SetResult();
            await allowReqAContinue.Task;
        };

        var reqA = vm.LoadAsync();
        await reqAFailed.Task;

        vm.CancelPendingLoad();
        var reqB = vm.LoadAsync();
        await reqB;

        Assert.True(vm.HasData);
        Assert.False(vm.HasError);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);

        allowReqAContinue.SetResult();
        await reqA;

        Assert.True(vm.HasData);
        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.Equal("", vm.ErrorMessage);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
        var chunk = Assert.Single(vm.FilteredChunks);
        Assert.Equal("c-fresh", chunk.ChunkId);
    }

    [Fact]
    public async Task RequestA_VerifiedCurrent_RequestBAttemptsReplaceBetweenCheckAndUpdate_SerializedWithoutOverwritingB()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var callCount = 0;
        var aResponse = BuildResponse(
            ReplicationHealth.Unavailable,
            healthy: 0, under: 0, unavailable: 1, over: 0,
            new ChunkReplicationStatus(0, "c-stale-a", 512, 3, 1, 0, 0, false, ReplicationHealth.Unavailable, new ValueList<ChunkReplicaInfo>()));
        var bResponse = BuildResponse(
            ReplicationHealth.Healthy,
            healthy: 2, under: 0, unavailable: 0, over: 0,
            new ChunkReplicationStatus(0, "c-fresh-b0", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>()),
            new ChunkReplicationStatus(1, "c-fresh-b1", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>()));

        var stub = new InterceptingClient(new FakeDfsClient(), async (_, _, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            await Task.Yield();
            return n == 1 ? aResponse : bResponse;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var events = new ConcurrentQueue<string>();
        using var bContended = new ManualResetEventSlim(false);
        var bFinishedCancel = false;
        var bCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? bTask = null;

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ReplicationStatusViewModel.HasData) &&
                vm.HasData &&
                vm.OverallHealthLabel == "UNAVAILABLE")
            {
                events.Enqueue("A:updated-snapshot");
                Assert.False(Volatile.Read(ref bFinishedCancel));
                Assert.False(bCompleted.Task.IsCompleted);
            }
        };

        vm.OnAfterCurrentRequestVerified = () =>
        {
            // Fires only once for Request A, strictly between IsCurrentRequest(A) == true and update()
            vm.OnAfterCurrentRequestVerified = null;
            events.Enqueue("A:verified-current");

            vm.OnUiStateLockContended = () =>
            {
                vm.OnUiStateLockContended = null;
                events.Enqueue("B:contended-on-lock");
                bContended.Set();
            };

            bTask = Task.Run(async () =>
            {
                try
                {
                    events.Enqueue("B:starting-replace");
                    vm.CancelPendingLoad();
                    Volatile.Write(ref bFinishedCancel, true);
                    events.Enqueue("B:cancelled-A");
                    await vm.LoadAsync().WaitAsync(timeout);
                    events.Enqueue("B:load-completed");
                    bCompleted.SetResult();
                }
                catch (Exception ex)
                {
                    bCompleted.TrySetException(ex);
                }
            });

            // Wait deterministically until B actually fails Monitor.TryEnter(_uiStateLock) and blocks
            Assert.True(bContended.Wait(timeout));

            // B must not finish CancelPendingLoad while A holds _uiStateLock
            Assert.False(Volatile.Read(ref bFinishedCancel));
            Assert.False(bCompleted.Task.IsCompleted);
        };

        var reqA = vm.LoadAsync();
        await reqA.WaitAsync(timeout);
        Assert.NotNull(bTask);
        await bTask!.WaitAsync(timeout);
        await bCompleted.Task.WaitAsync(timeout);

        Assert.True(Volatile.Read(ref bFinishedCancel));
        Assert.Equal(2, callCount);
        Assert.Equal(
            [
                "A:verified-current",
                "B:starting-replace",
                "B:contended-on-lock",
                "A:updated-snapshot",
                "B:cancelled-A",
                "B:load-completed"
            ],
            events.ToArray());

        Assert.True(vm.HasData);
        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
        Assert.Equal(2, vm.FilteredChunks.Count);
        Assert.Equal("c-fresh-b0", vm.FilteredChunks[0].ChunkId);
    }

    [Fact]
    public async Task RequestA_VerifiedCurrent_CancelAndDisposeBetweenCheckAndUpdate_AreSerialized()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var aResponse = BuildResponse(
            ReplicationHealth.Healthy,
            healthy: 1, under: 0, unavailable: 0, over: 0,
            new ChunkReplicationStatus(0, "c-a", 1024, 3, 3, 3, 3, true, ReplicationHealth.Healthy, new ValueList<ChunkReplicaInfo>()));

        var callCount = 0;
        var stub = new InterceptingClient(new FakeDfsClient(), async (_, _, _) =>
        {
            Interlocked.Increment(ref callCount);
            await Task.Yield();
            return aResponse;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var events = new ConcurrentQueue<string>();
        using var cancelContended = new ManualResetEventSlim(false);
        var cancelCompleted = false;
        var cancelDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? cancelTask = null;

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ReplicationStatusViewModel.HasData) && vm.HasData)
            {
                events.Enqueue("A:updated-snapshot");
                Assert.False(Volatile.Read(ref cancelCompleted));
                Assert.False(cancelDone.Task.IsCompleted);
            }
        };

        vm.OnAfterCurrentRequestVerified = () =>
        {
            vm.OnAfterCurrentRequestVerified = null;
            events.Enqueue("A:verified-current");

            vm.OnUiStateLockContended = () =>
            {
                vm.OnUiStateLockContended = null;
                events.Enqueue("CancelDispose:contended-on-lock");
                cancelContended.Set();
            };

            cancelTask = Task.Run(() =>
            {
                try
                {
                    events.Enqueue("CancelDispose:starting");
                    vm.CancelPendingLoad();
                    events.Enqueue("CancelDispose:cancelled");
                    vm.Dispose();
                    Volatile.Write(ref cancelCompleted, true);
                    events.Enqueue("CancelDispose:disposed");
                    cancelDone.SetResult();
                }
                catch (Exception ex)
                {
                    cancelDone.TrySetException(ex);
                }
            });

            // Wait deterministically until CancelPendingLoad actually fails Monitor.TryEnter(_uiStateLock) and blocks
            Assert.True(cancelContended.Wait(timeout));

            // CancelPendingLoad and Dispose must be serialized behind A's current-request update
            Assert.False(Volatile.Read(ref cancelCompleted));
            Assert.False(cancelDone.Task.IsCompleted);
        };

        await vm.LoadAsync().WaitAsync(timeout);
        Assert.NotNull(cancelTask);
        await cancelTask!.WaitAsync(timeout);
        await cancelDone.Task.WaitAsync(timeout);

        Assert.True(Volatile.Read(ref cancelCompleted));
        Assert.Equal(
            [
                "A:verified-current",
                "CancelDispose:starting",
                "CancelDispose:contended-on-lock",
                "A:updated-snapshot",
                "CancelDispose:cancelled",
                "CancelDispose:disposed"
            ],
            events.ToArray());

        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);

        // Disposed VM ignores subsequent LoadAsync
        await vm.LoadAsync().WaitAsync(timeout);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task CancelPendingLoad_ExecutesCancellationCallbacksOutsideLocks_WithoutCtsDisposeRace()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var callCount = 0;
        var req1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCallbackFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var req2Tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, ct) =>
        {
            var n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                var tcs = new TaskCompletionSource<ReplicationStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() =>
                {
                    callbackEntered.TrySetResult();
                    tcs.TrySetCanceled(ct);
                    Assert.True(allowCallbackFinish.Task.Wait(timeout));
                });
                req1Started.TrySetResult();
                return tcs.Task;
            }

            return req2Tcs.Task;
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });

        var req1 = vm.LoadAsync();
        await req1Started.Task.WaitAsync(timeout);

        var cancelTask = Task.Run(() => vm.CancelPendingLoad());
        await callbackEntered.Task.WaitAsync(timeout);

        // While req1's cancellation callback is still blocked inside Cts.Cancel():
        // 1) req1 finishes its finally block (deferring Cts.Dispose() via DisposePending instead of disposing prematurely).
        // 2) Another thread can call LoadAsync() for req2 without blocking on _uiStateLock or _loadLock.
        await req1.WaitAsync(timeout);
        Task? req2 = null;
        await Task.Run(() => { req2 = vm.LoadAsync(); }).WaitAsync(timeout);
        Assert.NotNull(req2);
        Assert.Equal(2, callCount);

        // Now let the cancellation callback finish; CompleteCancel will safely dispose req1's Cts.
        allowCallbackFinish.SetResult();
        await cancelTask.WaitAsync(timeout);

        req2Tcs.SetResult(BuildResponse(ReplicationHealth.Healthy, 1, 0, 0, 0));
        await req2!.WaitAsync(timeout);

        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
        Assert.Equal("HEALTHY", vm.OverallHealthLabel);
    }

    [Fact]
    public async Task LoadAsync_CleanupExceptionInFinally_StillCompletesTaskAndAllowsNextLoad()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var callCount = 0;
        var throwOnLoadingCleared = true;
        var stub = new InterceptingClient(new FakeDfsClient(), (_, _, _) =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(BuildResponse(ReplicationHealth.Healthy, 1, 0, 0, 0));
        });

        var vm = new ReplicationStatusViewModel(stub, "i-1", "/a.bin", "a.bin", () => { });
        vm.PropertyChanged += (_, args) =>
        {
            if (throwOnLoadingCleared &&
                args.PropertyName == nameof(ReplicationStatusViewModel.IsLoading) &&
                !vm.IsLoading)
            {
                throwOnLoadingCleared = false;
                throw new InvalidOperationException("Simulated cleanup/dispatcher failure");
            }
        };

        // LoadAsync must still complete Tcs and clear _activeRequest even when finally cleanup throws
        await vm.LoadAsync().WaitAsync(timeout);

        Assert.False(vm.IsLoading);
        Assert.True(vm.HasData);

        // Next LoadAsync must execute a new request rather than hanging on a stale active task
        await vm.LoadAsync().WaitAsync(timeout);
        Assert.Equal(2, callCount);
    }

    private sealed class InterceptingClient(
        IDfsClient inner,
        Func<string, int, CancellationToken, Task<ReplicationStatusResponse>> onGetReplicationStatus) : IDfsClient
    {
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken cancellationToken = default)
            => onGetReplicationStatus(fileId, version, cancellationToken);

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default) => inner.LoginAsync(username, password, ct);
        public Task LogoutAsync(CancellationToken ct = default) => inner.LogoutAsync(ct);
        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken ct = default) => inner.ListDirAsync(path, ct);
        public Task<ItemInfo> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken ct = default) => inner.ListVersionsAsync(path, ct);
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken ct = default) => inner.CreateFolderAsync(path, ct);
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken ct = default) => inner.RenameAsync(path, newName, ct);
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken ct = default) => inner.MoveAsync(path, newParentPath, ct);
        public Task DeleteItemAsync(string path, CancellationToken ct = default) => inner.DeleteItemAsync(path, ct);
        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken ct = default) => inner.UploadFileAsync(path, content, baseVersion, ct);
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken ct = default) => inner.DownloadFileAsync(path, destination, version, ct);
        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken ct = default) => inner.CreateUserAsync(username, password, ct);
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken ct = default) => inner.ListUsersAsync(ct);
        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken ct = default) => inner.SetUserDisabledAsync(userId, disabled, ct);
        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken ct = default) => inner.ResetPasswordAsync(userId, newPassword, ct);
    public Task<OrganizationInfo> CreateOrganizationAsync(string name, string slug, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OrganizationInfo>>([]);
    public Task DeleteOrganizationAsync(string organizationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task SetOrganizationMemberAsync(string organizationId, string userId, bool member, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken ct = default) => inner.CreateGroupAsync(name, ct);
        public Task DeleteGroupAsync(string groupId, CancellationToken ct = default) => inner.DeleteGroupAsync(groupId, ct);
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken ct = default) => inner.ListGroupsAsync(ct);
        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken ct = default) => inner.SetGroupMemberAsync(groupId, userId, member, ct);
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken ct = default) => inner.CreateRoleAsync(name, scope, permissions, ct);
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default) => inner.ListRolesAsync(ct);
        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken ct = default) => inner.UpdateRoleAsync(roleId, permissions, ct);
        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken ct = default) => inner.CreateGrantAsync(roleId, subjectType, subjectId, path, ct);
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken ct = default) => inner.ListGrantsAsync(path, subjectId, ct);
        public Task RevokeGrantAsync(string grantId, CancellationToken ct = default) => inner.RevokeGrantAsync(grantId, ct);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken ct = default) => inner.ListAuditAsync(from, to, userId, limit, ct);
        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken ct = default) => inner.ClusterStatusAsync(ct);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken ct = default) => inner.ClusterStatusDetailsAsync(ct);
        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken ct = default) => inner.GetWorkspaceInfoAsync(ct);
        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken ct = default) => inner.ListSharedWithMeAsync(ct);
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken ct = default) => inner.ListShareTargetsAsync(ct);
    }
}
