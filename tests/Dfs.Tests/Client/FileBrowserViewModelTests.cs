using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Fakes;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Xunit;

namespace Dfs.Tests.Client;

public sealed class FileBrowserViewModelTests : IDisposable
{
    private readonly string _testUserId = $"u-test-{Guid.NewGuid():N}";
    private readonly FakeDfsClient _fake = new();

    public void Dispose()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var bookmarkFile = Path.Combine(appData, "CentralizedDfs", $"shared_folders_{_testUserId}.json");
            if (File.Exists(bookmarkFile))
            {
                File.Delete(bookmarkFile);
            }
        }
        catch
        {
            // Ignore cleanup failure in tests.
        }
    }

    [Fact]
    public async Task LoadInitialWorkspaceAsync_NonAdmin_OpensPersonalFolderAndUpdatesDynamicBadge()
    {
        var stub = new FileBrowserStubClient(_fake)
        {
            Directories = new Dictionary<string, IReadOnlyList<ItemInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["/home/nguyen"] =
                [
                    new("f-1", "/home/nguyen/note.txt", "note.txt", ItemKind.File, 128, _testUserId, 1, DateTime.UtcNow)
                ],
                ["/groups/nhom-htpt"] =
                [
                    new("f-2", "/groups/nhom-htpt/spec.pdf", "spec.pdf", ItemKind.File, 512, "u-other-1234567890", 2, DateTime.UtcNow)
                ]
            }
        };

        var vm = new FileBrowserViewModel(stub, new UserRef(_testUserId, "nguyen"), isSystemAdmin: false);
        await vm.LoadInitialWorkspaceAsync();

        Assert.Equal("/home/nguyen", vm.CurrentPath);
        Assert.Equal("Thư mục cá nhân", vm.WorkspaceRoleBadgeText);
        Assert.False(vm.CanNavigateUp);
        var personalFile = Assert.Single(vm.Items);
        Assert.Equal("nguyen (Bạn)", personalFile.OwnerDisplay);

        vm.OpenSharedFolderDialogCommand.Execute(null);
        Assert.True(vm.IsOpenSharedFolderDialogOpen);

        vm.SharedFolderPathInput = "/groups/nhom-htpt";
        vm.ConfirmOpenSharedFolderCommand.Execute(null);
        await Task.Delay(50);

        Assert.False(vm.IsOpenSharedFolderDialogOpen);
        Assert.Equal("/groups/nhom-htpt", vm.CurrentPath);
        Assert.Equal("Thư mục được chia sẻ", vm.WorkspaceRoleBadgeText);
        Assert.False(vm.HasNoSharedWorkspaces);
        Assert.Contains(vm.SharedWorkspaces, w => w.FullPath == "/groups/nhom-htpt" && w.Name == "nhom-htpt");

        var sharedFile = Assert.Single(vm.Items);
        Assert.StartsWith("Người dùng #", sharedFile.OwnerDisplay);
    }

    [Fact]
    public async Task OpenSharedFolder_WhenForbidden_ShowsErrorAndDoesNotSaveShortcut()
    {
        var stub = new FileBrowserStubClient(_fake)
        {
            Directories = new Dictionary<string, IReadOnlyList<ItemInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["/home/nguyen"] = []
            },
            ForbiddenPaths = { "/groups/secret" }
        };

        var vm = new FileBrowserViewModel(stub, new UserRef(_testUserId, "nguyen"), isSystemAdmin: false);
        await vm.LoadInitialWorkspaceAsync();

        vm.OpenSharedFolderDialogCommand.Execute(null);
        vm.SharedFolderPathInput = "/groups/secret";
        vm.ConfirmOpenSharedFolderCommand.Execute(null);
        await Task.Delay(50);

        Assert.True(vm.IsOpenSharedFolderDialogOpen);
        Assert.True(vm.HasSharedFolderError);
        Assert.Contains("chưa được cấp quyền", vm.SharedFolderError);
        Assert.Empty(vm.SharedWorkspaces);
        Assert.Equal("/home/nguyen", vm.CurrentPath);
    }

    [Fact]
    public async Task RemoveSharedWorkspaceCommand_RemovesBookmarkCleanly()
    {
        var stub = new FileBrowserStubClient(_fake)
        {
            Directories = new Dictionary<string, IReadOnlyList<ItemInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["/home/nguyen"] = [],
                ["/groups/dev-team"] = []
            }
        };

        var vm = new FileBrowserViewModel(stub, new UserRef(_testUserId, "nguyen"), isSystemAdmin: false);
        await vm.LoadInitialWorkspaceAsync();

        vm.OpenSharedFolderDialogCommand.Execute(null);
        vm.SharedFolderPathInput = "/groups/dev-team";
        vm.ConfirmOpenSharedFolderCommand.Execute(null);
        await Task.Delay(50);

        var bookmark = Assert.Single(vm.SharedWorkspaces);
        vm.RemoveSharedWorkspaceCommand.Execute(bookmark);

        Assert.Empty(vm.SharedWorkspaces);
        Assert.True(vm.HasNoSharedWorkspaces);
    }

    [Fact]
    public async Task InfrastructureDetails_AreHiddenForRegularUsers_AndVisibleForAdmin()
    {
        var fileItem = new ItemInfo("f-1", "/home/nguyen/doc.txt", "doc.txt", ItemKind.File, 256, _testUserId, 1, DateTime.UtcNow);
        var stub = new FileBrowserStubClient(_fake)
        {
            Directories = new Dictionary<string, IReadOnlyList<ItemInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["/home/nguyen"] = [fileItem],
                ["/"] = [fileItem]
            }
        };

        var userVm = new FileBrowserViewModel(stub, new UserRef(_testUserId, "nguyen"), isSystemAdmin: false, canInspectInfrastructure: false);
        await userVm.LoadInitialWorkspaceAsync();
        userVm.SelectedItem = Assert.Single(userVm.Items);

        Assert.False(userVm.CanInspectInfrastructure);
        Assert.False(userVm.CanOpenReplicationStatus);
        Assert.False(userVm.SelectedItem.ShowReplicationMenuOption);

        userVm.OpenReplicationStatusDialogCommand.Execute(userVm.SelectedItem);
        Assert.False(userVm.IsReplicationStatusDialogOpen);

        userVm.OpenVersionHistoryDialogCommand.Execute(userVm.SelectedItem);
        Assert.True(userVm.IsVersionHistoryDialogOpen);
        Assert.NotNull(userVm.VersionHistoryVm);
        Assert.False(userVm.VersionHistoryVm!.ShowTechnicalDetails);

        var adminVm = new FileBrowserViewModel(stub, new UserRef("u-admin", "admin"), isSystemAdmin: true);
        await adminVm.LoadInitialWorkspaceAsync();
        adminVm.SelectedItem = Assert.Single(adminVm.Items);

        Assert.True(adminVm.CanInspectInfrastructure);
        Assert.True(adminVm.CanOpenReplicationStatus);
        Assert.True(adminVm.SelectedItem.ShowReplicationMenuOption);

        adminVm.OpenVersionHistoryDialogCommand.Execute(adminVm.SelectedItem);
        Assert.True(adminVm.VersionHistoryVm!.ShowTechnicalDetails);
    }

    [Fact]
    public async Task SetUploadLocalFiles_SupportsMultipleFilesRemoveAndAutoNavigatesToTransfers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dfs_multi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "doc1.txt");
            var file2 = Path.Combine(tempDir, "doc2.txt");
            var file3 = Path.Combine(tempDir, "doc3.txt");
            await File.WriteAllTextAsync(file1, "alpha");
            await File.WriteAllTextAsync(file2, "beta-123");
            await File.WriteAllTextAsync(file3, "gamma-4567");

            var stub = new FileBrowserStubClient(_fake)
            {
                Directories = new Dictionary<string, IReadOnlyList<ItemInfo>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["/home/nguyen"] =
                    [
                        new("f-existing", "/home/nguyen/doc2.txt", "doc2.txt", ItemKind.File, 10, _testUserId, 3, DateTime.UtcNow)
                    ]
                }
            };

            var vm = new FileBrowserViewModel(stub, new UserRef(_testUserId, "nguyen"), isSystemAdmin: false);
            await vm.LoadInitialWorkspaceAsync();

            var queued = new List<(string Name, string Dest, long Size, int BaseVersion, string LocalPath)>();
            var navigateCount = 0;
            vm.UploadRequested = (name, dest, size, baseVer, localPath) =>
                queued.Add((name, dest, size, baseVer, localPath));
            vm.NavigateToTransfersRequested = () => navigateCount++;

            vm.OpenUploadDialogCommand.Execute(null);
            Assert.True(vm.IsUploadDialogOpen);
            Assert.False(vm.CanConfirmUpload);

            vm.SetUploadLocalFiles([file1, file2, file3, file2]); // duplicate file2 ignored
            Assert.Equal(3, vm.UploadSelectedFiles.Count);
            Assert.True(vm.HasMultipleUploadFiles);
            Assert.False(vm.HasSingleUploadFile);
            Assert.True(vm.CanConfirmUpload);
            Assert.Contains("3 tệp", vm.UploadSelectionSummary);

            // Remove one file -> 2 remain
            vm.RemoveSelectedUploadFileCommand.Execute(vm.UploadSelectedFiles[2]);
            Assert.Equal(2, vm.UploadSelectedFiles.Count);
            Assert.True(vm.HasMultipleUploadFiles);

            // Confirm upload of 2 files -> queues both & triggers auto-navigate
            vm.ConfirmUploadCommand.Execute(null);
            Assert.False(vm.IsUploadDialogOpen);
            Assert.Equal(2, queued.Count);
            Assert.Equal(("doc1.txt", "/home/nguyen", 5L, 0, file1), queued[0]);
            Assert.Equal(("doc2.txt", "/home/nguyen", 8L, 3, file2), queued[1]);
            Assert.True(vm.ShowViewTransfers);
            Assert.Equal(1, navigateCount);

            // Single small file upload -> keeps current tab, exposes ViewTransfers notification button
            queued.Clear();
            vm.OpenUploadDialogCommand.Execute(null);
            vm.SetUploadLocalFiles([file3]);
            Assert.True(vm.HasSingleUploadFile);
            Assert.False(vm.HasMultipleUploadFiles);
            vm.ConfirmUploadCommand.Execute(null);

            Assert.Single(queued);
            Assert.True(vm.ShowViewTransfers);
            Assert.Equal(1, navigateCount); // not auto-navigated for single small file

            vm.ViewTransfersFromNotificationCommand.Execute(null);
            Assert.Equal(2, navigateCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SingleLargeFileUpload_TriggersAutoNavigateToTransfers()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"dfs_big_{Guid.NewGuid():N}.bin");
        try
        {
            await using (var fs = File.Create(tempFile))
            {
                fs.SetLength(5 * 1024 * 1024); // Exactly 5 MB threshold
            }

            var stub = new FileBrowserStubClient(_fake)
            {
                Directories = new Dictionary<string, IReadOnlyList<ItemInfo>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["/home/nguyen"] = []
                }
            };

            var vm = new FileBrowserViewModel(stub, new UserRef(_testUserId, "nguyen"), isSystemAdmin: false);
            await vm.LoadInitialWorkspaceAsync();

            var navigated = false;
            var queuedCount = 0;
            vm.UploadRequested = (_, _, _, _, _) => queuedCount++;
            vm.NavigateToTransfersRequested = () => navigated = true;

            vm.OpenUploadDialogCommand.Execute(null);
            vm.SetUploadLocalPath(tempFile);
            vm.ConfirmUploadCommand.Execute(null);

            Assert.Equal(1, queuedCount);
            Assert.True(vm.ShowViewTransfers);
            Assert.True(navigated);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    private sealed class FileBrowserStubClient(IDfsClient inner) : IDfsClient
    {
        public Dictionary<string, IReadOnlyList<ItemInfo>> Directories { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ForbiddenPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken ct = default)
        {
            if (ForbiddenPaths.Contains(path))
                throw new DfsException(ErrorCode.Forbidden, "Access denied.");
            if (Directories.TryGetValue(path, out var items))
                return Task.FromResult(items);
            throw new DfsException(ErrorCode.NotFound, $"Path '{path}' not found.");
        }

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default) => inner.LoginAsync(username, password, ct);
        public Task LogoutAsync(CancellationToken ct = default) => inner.LogoutAsync(ct);
        public Task<ItemInfo> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken ct = default) => inner.ListVersionsAsync(path, ct);
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken ct = default) => inner.CreateFolderAsync(path, ct);
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken ct = default) => inner.RenameAsync(path, newName, ct);
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken ct = default) => inner.MoveAsync(path, newParentPath, ct);
        public Task DeleteItemAsync(string path, CancellationToken ct = default) => inner.DeleteItemAsync(path, ct);
        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken ct = default) => inner.UploadFileAsync(path, content, baseVersion, ct);
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken ct = default) => inner.DownloadFileAsync(path, destination, version, ct);
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken ct = default) => inner.ListUsersAsync(ct);
        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken ct = default) => inner.CreateUserAsync(username, password, ct);
        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken ct = default) => inner.SetUserDisabledAsync(userId, disabled, ct);
        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken ct = default) => inner.ResetPasswordAsync(userId, newPassword, ct);
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken ct = default) => inner.ListGroupsAsync(ct);
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken ct = default) => inner.CreateGroupAsync(name, ct);
        public Task DeleteGroupAsync(string groupId, CancellationToken ct = default) => inner.DeleteGroupAsync(groupId, ct);
        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken ct = default) => inner.SetGroupMemberAsync(groupId, userId, member, ct);
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default) => inner.ListRolesAsync(ct);
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken ct = default) => inner.CreateRoleAsync(name, scope, permissions, ct);
        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken ct = default) => inner.UpdateRoleAsync(roleId, permissions, ct);
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken ct = default) => inner.ListGrantsAsync(path, subjectId, ct);
        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken ct = default) => inner.CreateGrantAsync(roleId, subjectType, subjectId, path, ct);
        public Task RevokeGrantAsync(string grantId, CancellationToken ct = default) => inner.RevokeGrantAsync(grantId, ct);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken ct = default) => inner.ListAuditAsync(from, to, userId, limit, ct);
        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken ct = default) => inner.ClusterStatusAsync(ct);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken ct = default) => inner.ClusterStatusDetailsAsync(ct);
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken ct = default) => inner.GetReplicationStatusAsync(fileId, version, ct);
    }
}
