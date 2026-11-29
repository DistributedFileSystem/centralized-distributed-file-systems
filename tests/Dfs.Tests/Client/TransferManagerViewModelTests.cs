using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken cancellationToken = default) => _inner.CreateGroupAsync(name, cancellationToken);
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
}
