using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.Models;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Fakes;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Xunit;

namespace Dfs.Tests.Client;

public class TransferManagerViewModelTests
{
    private readonly FakeDfsClient _fakeClient = new();

    [Fact]
    public void Constructor_InitializesEmptyTransfers()
    {
        var vm = new TransferManagerViewModel(_fakeClient);

        Assert.NotNull(vm.Transfers);
        Assert.Equal("all", vm.Filter);
        Assert.True(vm.IsAllFilter);
        Assert.False(vm.HasUnavailableAlert);
    }

    [Fact]
    public async Task QueueNewUpload_AddsActiveTransfer()
    {
        var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadGate = new TaskCompletionSource<CommitUploadResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new UploadStubClient((_, _, _, ct) =>
        {
            uploadStarted.TrySetResult();
            return uploadGate.Task.WaitAsync(ct);
        });
        var vm = new TransferManagerViewModel(stub);

        try
        {
            vm.QueueNewUpload(
                "report.pdf",
                "/projects/dfs",
                8 * 1024 * 1024,
                openLocalContent: () => new MemoryStream(new byte[1024]));

            await uploadStarted.Task;

            Assert.Single(vm.Transfers);
            var item = vm.Transfers[0];
            Assert.Equal("report.pdf", item.FileName);
            Assert.Equal("/projects/dfs/report.pdf", item.DestinationPath);
            Assert.Equal("Upload", item.Direction);
            Assert.Equal(2, item.Chunks.Count); // 8MB = 2 chunks of 4MB
            Assert.True(item.IsActive);
            Assert.True(item.CanCancel);
        }
        finally
        {
            uploadGate.TrySetCanceled();
        }
    }

    [Fact]
    public async Task CancelTransfer_SetsCancelledState()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new UploadStubClient(async (_, content, _, ct) =>
        {
            try
            {
                var buffer = new byte[64];
                await content.ReadExactlyAsync(buffer, ct);
                throw new InvalidOperationException("Expected upload stream read to be cancelled.");
            }
            finally
            {
                uploadFinished.TrySetResult();
            }
        });
        var vm = new TransferManagerViewModel(stub);

        vm.QueueNewUpload(
            "large_dataset.bin",
            "/projects",
            16 * 1024 * 1024,
            openLocalContent: () => new BlockingReadStream(readStarted));
        var item = vm.Transfers[0];

        await readStarted.Task;
        Assert.True(item.IsActive);
        Assert.True(item.CanCancel);

        vm.CancelTransferCommand.Execute(item);
        await uploadFinished.Task;

        Assert.False(item.IsActive);
        Assert.True(item.IsCancelled);
        Assert.False(item.CanCancel);
        Assert.True(item.CanRetry);
        Assert.Contains("hủy", item.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Filter_SeparatesActiveAndCompleted()
    {
        var vm = new TransferManagerViewModel(_fakeClient);
        vm.QueueNewUpload("file1.txt", "/projects", 1024);
        vm.QueueNewUpload("file2.txt", "/projects", 1024);

        // Note: QueueNewUpload inserts at index 0, so Transfers[0] is file2.txt, Transfers[1] is file1.txt
        var item2 = vm.Transfers.First(t => t.FileName == "file2.txt");
        item2.Cancel(); // item2 cancelled

        var item1 = vm.Transfers.First(t => t.FileName == "file1.txt");
        item1.IsActive = false;
        item1.IsCompleted = true;

        vm.Filter = "active";
        Assert.Empty(vm.FilteredTransfers);

        vm.Filter = "completed";
        Assert.Single(vm.FilteredTransfers);
        Assert.Equal("file1.txt", vm.FilteredTransfers.First().FileName);

        vm.Filter = "all";
        Assert.Equal(2, vm.FilteredTransfers.Count());
    }

    [Fact]
    public void ClearCompleted_RemovesOnlyCompletedItems()
    {
        var vm = new TransferManagerViewModel(_fakeClient);
        vm.QueueNewUpload("active.zip", "/projects", 1024);
        vm.QueueNewUpload("completed.zip", "/projects", 1024);

        var completedItem = vm.Transfers.First(t => t.FileName == "completed.zip");
        completedItem.IsActive = false;
        completedItem.IsCompleted = true;

        vm.ClearCompletedCommand.Execute(null);

        Assert.Single(vm.Transfers);
        Assert.Equal("active.zip", vm.Transfers[0].FileName);
    }

    [Fact]
    public async Task UserShellViewModel_DownloadRequested_QueuesDownloadInTransferManager()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var shell = new UserShellViewModel(_fakeClient, new UserRef("u-demo", "demo"), () => { });

        var fileItem = new UiFileItem(new ItemInfo("i-1", "/projects/dfs/readme.txt", "readme.txt", ItemKind.File, 2048, "demo", 1, DateTime.UtcNow));
        shell.FileBrowserVm.DownloadItemCommand.Execute(fileItem);

        Assert.Single(shell.TransferManagerVm.Transfers);
        var transfer = shell.TransferManagerVm.Transfers[0];
        Assert.Equal("Download", transfer.Direction);
        Assert.Equal("readme.txt", transfer.FileName);
        Assert.Equal("/projects/dfs/readme.txt", transfer.DestinationPath);
    }

    [Fact]
    public async Task QueueNewDownload_WithWorkingClient_WritesFileAndCompletes()
    {
        var expectedBytes = Encoding.UTF8.GetBytes("real-dfs-download-payload");
        var completionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new DownloadStubClient(_fakeClient, async (path, dest, version, ct) =>
        {
            Assert.Equal("/projects/dfs/readme.txt", path);
            Assert.Equal(2, version);
            await dest.WriteAsync(expectedBytes, ct);
            completionTcs.TrySetResult();
        });

        var tempFile = Path.Combine(Path.GetTempPath(), $"dfs_dl_test_{Guid.NewGuid():N}.txt");
        try
        {
            var vm = new TransferManagerViewModel(client);
            vm.QueueNewDownload("/projects/dfs/readme.txt", "readme_v2.txt", expectedBytes.Length, version: 2, localFilePath: tempFile);

            await completionTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Give the continuation a moment to finalize item state after stream dispose
            for (int i = 0; i < 20 && !vm.Transfers[0].IsCompleted; i++)
            {
                await Task.Delay(20);
            }

            var item = vm.Transfers[0];
            Assert.True(item.IsCompleted);
            Assert.False(item.IsFailed);
            Assert.Equal(100, item.Progress);
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task QueueNewDownload_WhenServerUnavailable_SetsFailedAndCleansPartialFile()
    {
        var failedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new DownloadStubClient(_fakeClient, (_, _, _, _) =>
        {
            failedTcs.TrySetResult();
            return Task.FromException(new DfsException(ErrorCode.Unavailable, "DataServer down"));
        });

        var tempFile = Path.Combine(Path.GetTempPath(), $"dfs_dl_fail_{Guid.NewGuid():N}.txt");
        try
        {
            var vm = new TransferManagerViewModel(client);
            vm.QueueNewDownload("/projects/dfs/readme.txt", "readme.txt", 1024, localFilePath: tempFile);

            await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 20 && !vm.Transfers[0].IsFailed; i++)
            {
                await Task.Delay(20);
            }

            var item = vm.Transfers[0];
            Assert.True(item.IsFailed);
            Assert.False(item.IsCompleted);
            Assert.True(vm.HasUnavailableAlert);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task QueueNewUpload_WhenConflictThrown_OpensConflictDialog()
    {
        var conflictHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new UploadStubClient((_, _, _, _) =>
            throw new DfsException(ErrorCode.Conflict, "Version mismatch: expected 1, current 2."));
        var vm = new TransferManagerViewModel(stub);
        vm.ConflictDialogVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConflictDialogViewModel.IsOpen) && vm.ConflictDialogVm.IsOpen)
            {
                conflictHandled.TrySetResult();
            }
        };

        vm.QueueNewUpload(
            "report.pdf",
            "/projects/dfs",
            1024,
            baseVersion: 1,
            openLocalContent: () => new MemoryStream(new byte[128]));

        await conflictHandled.Task;

        Assert.True(vm.ConflictDialogVm.IsOpen);
        Assert.Equal("/projects/dfs/report.pdf", vm.ConflictDialogVm.FilePath);
        Assert.Equal("v1", vm.ConflictDialogVm.BaseVersionText);

        vm.ConflictDialogVm.CancelCommand.Execute(null);
        await Task.Delay(50);

        var item = vm.Transfers[0];
        Assert.False(item.IsActive);
        Assert.True(item.IsCancelled);
        Assert.Contains("xung đột", item.Status, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class UploadStubClient : IDfsClient
    {
        private readonly FakeDfsClient _inner = new();
        private readonly Func<string, Stream, int, CancellationToken, Task<CommitUploadResponse>> _onUpload;

        public UploadStubClient(Func<string, Stream, int, CancellationToken, Task<CommitUploadResponse>> onUpload)
        {
            _onUpload = onUpload;
        }

        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken cancellationToken = default) =>
            _onUpload(path, content, baseVersion, cancellationToken);

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken cancellationToken = default) => _inner.LoginAsync(username, password, cancellationToken);
        public Task LogoutAsync(CancellationToken cancellationToken = default) => _inner.LogoutAsync(cancellationToken);
        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken cancellationToken = default) => _inner.ListDirAsync(path, cancellationToken);
        public Task<ItemInfo> StatAsync(string path, CancellationToken cancellationToken = default) => _inner.StatAsync(path, cancellationToken);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken cancellationToken = default) => _inner.ListVersionsAsync(path, cancellationToken);
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken cancellationToken = default) => _inner.CreateFolderAsync(path, cancellationToken);
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken cancellationToken = default) => _inner.RenameAsync(path, newName, cancellationToken);
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken cancellationToken = default) => _inner.MoveAsync(path, newParentPath, cancellationToken);
        public Task DeleteItemAsync(string path, CancellationToken cancellationToken = default) => _inner.DeleteItemAsync(path, cancellationToken);
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken cancellationToken = default) => _inner.DownloadFileAsync(path, destination, version, cancellationToken);
        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken cancellationToken = default) => _inner.CreateUserAsync(username, password, cancellationToken);
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default) => _inner.ListUsersAsync(cancellationToken);
        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken cancellationToken = default) => _inner.SetUserDisabledAsync(userId, disabled, cancellationToken);
        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken cancellationToken = default) => _inner.ResetPasswordAsync(userId, newPassword, cancellationToken);
        public Task<OrganizationInfo> CreateOrganizationAsync(string name, string slug, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OrganizationInfo>>([]);
        public Task DeleteOrganizationAsync(string organizationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetOrganizationMemberAsync(string organizationId, string userId, bool member, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken cancellationToken = default) => _inner.CreateGroupAsync(name, cancellationToken);
        public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => _inner.DeleteGroupAsync(groupId, cancellationToken);
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default) => _inner.ListGroupsAsync(cancellationToken);
        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken cancellationToken = default) => _inner.SetGroupMemberAsync(groupId, userId, member, cancellationToken);
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => _inner.CreateRoleAsync(name, scope, permissions, cancellationToken);
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default) => _inner.ListRolesAsync(cancellationToken);
        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => _inner.UpdateRoleAsync(roleId, permissions, cancellationToken);
        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken cancellationToken = default) => _inner.CreateGrantAsync(roleId, subjectType, subjectId, path, cancellationToken);
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken cancellationToken = default) => _inner.ListGrantsAsync(path, subjectId, cancellationToken);
        public Task RevokeGrantAsync(string grantId, CancellationToken cancellationToken = default) => _inner.RevokeGrantAsync(grantId, cancellationToken);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken cancellationToken = default) => _inner.ListAuditAsync(from, to, userId, limit, cancellationToken);
        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken cancellationToken = default) => _inner.ClusterStatusAsync(cancellationToken);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken cancellationToken = default) => _inner.ClusterStatusDetailsAsync(cancellationToken);
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken cancellationToken = default) => _inner.GetReplicationStatusAsync(fileId, version, cancellationToken);
        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken cancellationToken = default) => _inner.GetWorkspaceInfoAsync(cancellationToken);
        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken cancellationToken = default) => _inner.ListSharedWithMeAsync(cancellationToken);
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken cancellationToken = default) => _inner.ListShareTargetsAsync(cancellationToken);
    }

    private sealed class BlockingReadStream : Stream
    {
        private readonly TaskCompletionSource _readStarted;

        public BlockingReadStream(TaskCompletionSource readStarted)
        {
            _readStarted = readStarted;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _readStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _readStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class DownloadStubClient(
        IDfsClient inner,
        Func<string, Stream, int, CancellationToken, Task> onDownload) : IDfsClient
    {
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
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken ct = default) => onDownload(path, destination, version, ct);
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
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken ct = default) => inner.GetReplicationStatusAsync(fileId, version, ct);
        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken ct = default) => inner.GetWorkspaceInfoAsync(ct);
        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken ct = default) => inner.ListSharedWithMeAsync(ct);
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken ct = default) => inner.ListShareTargetsAsync(ct);
    }

    [Fact]
    public async Task UserShellViewModel_FileBrowserSavePicker_ForwardsChosenPathAndRespectsCancel()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var shell = new UserShellViewModel(_fakeClient, new UserRef("u-demo", "demo"), () => { });

        var fileItem = new UiFileItem(new ItemInfo("i-1", "/projects/dfs/readme.txt", "readme.txt", ItemKind.File, 1024, "demo", 1, DateTime.UtcNow));

        // 1. User cancels SaveFilePicker -> no transfer queued
        shell.FileBrowserVm.PickSaveFilePathAsync = _ => Task.FromResult<string?>(null);
        shell.FileBrowserVm.DownloadItemCommand.Execute(fileItem);
        await Task.Delay(50);
        Assert.Empty(shell.TransferManagerVm.Transfers);

        // 2. User selects a custom local path -> forwarded to TransferManager
        var chosenPath = Path.Combine(Path.GetTempPath(), $"dfs_pick_{Guid.NewGuid():N}.txt");
        shell.FileBrowserVm.PickSaveFilePathAsync = _ => Task.FromResult<string?>(chosenPath);
        shell.FileBrowserVm.DownloadItemCommand.Execute(fileItem);
        await Task.Delay(50);

        Assert.Single(shell.TransferManagerVm.Transfers);
        Assert.Equal(chosenPath, shell.TransferManagerVm.Transfers[0].LocalFilePath);
        Assert.Equal(Path.GetFileName(chosenPath), shell.TransferManagerVm.Transfers[0].FileName);
    }

    [Fact]
    public void UiTransferItem_CancelAndRetry_ResetEtaAndSpeedWithPropertyChanged()
    {
        var item = new UiTransferItem
        {
            IsActive = true,
            Speed = "12.5 MB/s",
            EtaText = "00:01:20",
            Progress = 45
        };

        var changed = new List<string>();
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null) changed.Add(e.PropertyName);
        };

        item.Cancel();

        Assert.False(item.IsActive);
        Assert.True(item.IsCancelled);
        Assert.Equal("0 MB/s", item.Speed);
        Assert.Equal("--", item.EtaText);
        Assert.Contains(nameof(UiTransferItem.Speed), changed);
        Assert.Contains(nameof(UiTransferItem.EtaText), changed);

        // Retry resets stale speed/ETA immediately
        var vm = new TransferManagerViewModel(_fakeClient);
        item.Speed = "9.9 MB/s";
        item.EtaText = "00:00:45";
        vm.RetryTransferCommand.Execute(item);

        Assert.Equal("0 MB/s", item.Speed);
        Assert.Equal("--", item.EtaText);
        item.Cancel();
    }

    [Fact]
    public void ApplyTransferProgress_AfterTerminalStateOrCancellation_DoesNotOverwriteState()
    {
        var vm = new TransferManagerViewModel(_fakeClient);

        // Completed item should not be overwritten by late progress callback
        var completed = new UiTransferItem
        {
            IsActive = false,
            IsCompleted = true,
            Progress = 100,
            Speed = "0 MB/s",
            EtaText = "00:00:00",
            Status = "Hoàn tất"
        };
        var updatedCompleted = vm.ApplyTransferProgress(completed, 512, 1024, 1.0, isDownload: true, CancellationToken.None);
        Assert.False(updatedCompleted);
        Assert.Equal(100, completed.Progress);
        Assert.Equal("0 MB/s", completed.Speed);
        Assert.Equal("00:00:00", completed.EtaText);
        Assert.Equal("Hoàn tất", completed.Status);

        // Cancelled token should not overwrite active item
        var active = new UiTransferItem
        {
            IsActive = true,
            Progress = 30,
            Speed = "0 MB/s",
            EtaText = "--",
            Status = "Đã hủy bởi người dùng"
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var updatedCancelled = vm.ApplyTransferProgress(active, 800, 1024, 1.0, isDownload: false, cts.Token);
        Assert.False(updatedCancelled);
        Assert.Equal(30, active.Progress);
        Assert.Equal("--", active.EtaText);
    }

    [Fact]
    public async Task FileBrowserViewModel_VersionDownload_HandlesCancelErrorAndChosenPath()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var shell = new UserShellViewModel(_fakeClient, new UserRef("u-demo", "demo"), () => { });

        // 1. User cancels picker -> no transfer queued, no error notification
        shell.FileBrowserVm.PickSaveFileAsync = _ => Task.FromResult(new SaveFilePickResult(Cancelled: true, LocalPath: null));
        await shell.FileBrowserVm.ExecuteDownloadVersionAsync("/projects/dfs/readme.txt", "readme_v1.txt", 1024, 1);
        Assert.Empty(shell.TransferManagerVm.Transfers);
        Assert.False(shell.FileBrowserVm.NotificationIsError);

        // 2. StorageProvider unavailable -> shows error notification instead of silent fail
        shell.FileBrowserVm.PickSaveFileAsync = _ => Task.FromResult(new SaveFilePickResult(Cancelled: false, LocalPath: null, ErrorMessage: "Picker unavailable"));
        await shell.FileBrowserVm.ExecuteDownloadVersionAsync("/projects/dfs/readme.txt", "readme_v1.txt", 1024, 1);
        Assert.Empty(shell.TransferManagerVm.Transfers);
        Assert.True(shell.FileBrowserVm.NotificationIsError);
        Assert.Contains("Picker unavailable", shell.FileBrowserVm.NotificationMessage);

        // 3. Picker chooses local path -> queues version download with local path
        var chosenPath = Path.Combine(Path.GetTempPath(), $"dfs_ver_{Guid.NewGuid():N}.txt");
        shell.FileBrowserVm.PickSaveFileAsync = _ => Task.FromResult(new SaveFilePickResult(Cancelled: false, LocalPath: chosenPath));
        await shell.FileBrowserVm.ExecuteDownloadVersionAsync("/projects/dfs/readme.txt", "readme_v1.txt", 1024, 1);

        Assert.Single(shell.TransferManagerVm.Transfers);
        Assert.Equal(1, shell.TransferManagerVm.Transfers[0].Version);
        Assert.Equal(chosenPath, shell.TransferManagerVm.Transfers[0].LocalFilePath);
    }
}
