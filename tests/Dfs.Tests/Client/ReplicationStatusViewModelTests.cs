using System;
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
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken ct = default) => inner.CreateGroupAsync(name, ct);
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
    }
}
