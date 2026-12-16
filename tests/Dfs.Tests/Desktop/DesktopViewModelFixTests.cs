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
using Dfs.Shared.Security;
using Xunit;

namespace Dfs.Tests.Desktop;

public sealed class DesktopViewModelFixTests
{
    private static readonly UserRef RegularUser = new("u-alice", "alice");
    private static readonly UserRef AdminUser = new("u-admin", "admin");

    [Fact]
    public async Task B2EnterpriseShell_RbacGate_BlocksAdminNavForRegularUsers_AllowsOrgs()
    {
        var client = new DelegatingDfsClient(new FakeDfsClient());
        using var shell = new B2EnterpriseShellViewModel(
            client,
            RegularUser,
            onLogout: () => { },
            onSwitchToClassicUi: () => { },
            endpointDisplay: "127.0.0.1:7000",
            roleBadgeText: "THÀNH VIÊN",
            isSystemAdmin: false,
            hasAdminPanelAccess: false,
            canManageRoles: false,
            canViewCluster: false,
            canViewAudit: false);

        Assert.False(shell.NavigateUsersCommand.CanExecute(null));
        Assert.False(shell.NavigateGroupsCommand.CanExecute(null));
        Assert.False(shell.NavigateGrantsCommand.CanExecute(null));
        Assert.False(shell.NavigateRolesCommand.CanExecute(null));
        Assert.False(shell.NavigateAccessControlCommand.CanExecute(null));
        Assert.True(shell.NavigateOrgsCommand.CanExecute(null));

        var initialSection = shell.ActiveSection;
        await ((AsyncRelayCommand)shell.NavigateUsersCommand).ExecuteAsync();
        await ((AsyncRelayCommand)shell.NavigateRolesCommand).ExecuteAsync();
        Assert.Equal(initialSection, shell.ActiveSection);
    }

    [Fact]
    public async Task DashboardRefresh_DoesNotClobberActiveSubfolderOrOrgPath()
    {
        var client = new DelegatingDfsClient(new FakeDfsClient())
        {
            OnGetWorkspaceInfo = _ => Task.FromResult(new WorkspaceInfo(
                UserId: RegularUser.Id,
                HomePath: "/home/alice",
                RootItemId: "root-alice",
                QuotaLimitBytes: 10 * 1024 * 1024,
                UsedBytes: 1024,
                PendingBytes: 0,
                IsAdmin: false))
        };

        using var shell = new B2EnterpriseShellViewModel(
            client,
            RegularUser,
            onLogout: () => { },
            onSwitchToClassicUi: () => { },
            endpointDisplay: "127.0.0.1:7000",
            roleBadgeText: "THÀNH VIÊN",
            isSystemAdmin: false,
            hasAdminPanelAccess: false,
            canManageRoles: false,
            canViewCluster: false,
            canViewAudit: false);

        await ((AsyncRelayCommand)shell.RefreshDashboardCommand).ExecuteAsync();

        // Simulate user navigating into an organization root or subfolder
        await shell.FileBrowserVm.OpenBucketRootAsync("/orgs/acme");
        shell.FileBrowserVm.CurrentPath = "/orgs/acme/reports";

        // Trigger another dashboard refresh
        await ((AsyncRelayCommand)shell.RefreshDashboardCommand).ExecuteAsync();

        Assert.Equal("/orgs/acme", shell.FileBrowserVm.WorkspaceRootPath);
        Assert.Equal("/orgs/acme/reports", shell.FileBrowserVm.CurrentPath);
    }

    [Fact]
    public async Task RoleEditor_OrganizationRole_IncludesBothOrgAndItemPermissions()
    {
        var orgRole = new RoleInfo(
            "r-org-custom",
            "Org Lead",
            RoleScope.Organization,
            BuiltIn: false,
            new ValueList<string>(["org.member.manage", Permission.FileRead, Permission.FileWrite]));

        var client = new DelegatingDfsClient(new FakeDfsClient())
        {
            OnListRoles = _ => Task.FromResult<IReadOnlyList<RoleInfo>>([orgRole])
        };

        var vm = new RoleEditorViewModel(client, canManageRoles: true);
        await vm.LoadRolesAsync();

        Assert.NotNull(vm.SelectedRole);
        Assert.Equal(RoleScope.Organization, vm.SelectedRole!.Scope);
        Assert.Contains(vm.VisiblePermissions, p => p.Key == "org.member.manage" && p.IsChecked);
        Assert.Contains(vm.VisiblePermissions, p => p.Key == Permission.FileRead && p.IsChecked);
        Assert.Contains(vm.VisiblePermissions, p => p.Key == Permission.FileWrite && p.IsChecked);
        Assert.DoesNotContain(vm.VisiblePermissions, p => p.Scope == RoleScope.System);
    }

    [Fact]
    public async Task LoginViewModel_Register_PassesAutoTargetMode_AndResetForLogoutClearsFields()
    {
        string? capturedTargetMode = null;
        LoginResponse? capturedResponse = null;

        var fake = new FakeDfsClient();
        var client = new DelegatingDfsClient(fake)
        {
            OnRegister = (u, _, _) => Task.FromResult(new UserRef("u-new", u)),
            OnLogin = (u, _, _) => Task.FromResult(new LoginResponse(
                RequestId: "req-1",
                Session: "s-1",
                ExpiresAt: DateTime.UtcNow.AddHours(1),
                User: new UserRef("u-new", u),
                SystemRoles: new ValueList<string>(),
                Permissions: new ValueList<string>()))
        };

        var vm = new LoginViewModel(
            client,
            (resp, mode) =>
            {
                capturedResponse = resp;
                capturedTargetMode = mode;
            },
            _ => client);

        vm.IsRegisterMode = true;
        vm.Endpoint = "10.0.0.5:7000";
        vm.Username = "newuser";
        vm.Password = "secret123";
        vm.ConfirmPassword = "secret123";
        vm.IsConfirmPasswordRevealed = true;

        await ((AsyncRelayCommand)vm.SubmitAuthCommand).ExecuteAsync();

        Assert.NotNull(capturedResponse);
        Assert.Equal("auto", capturedTargetMode);

        vm.IsRegisterMode = true;
        vm.ConfirmPassword = "abc";
        vm.IsConfirmPasswordRevealed = true;
        vm.ResetForLogout();

        Assert.Equal("", vm.ConfirmPassword);
        Assert.False(vm.IsConfirmPasswordRevealed);
        Assert.False(vm.IsRegisterMode);
    }

    [Fact]
    public async Task AdminShellViewModel_PassesCurrentUserId_AndGatesRepairOnCanViewCluster()
    {
        var disableCalled = false;
        var client = new DelegatingDfsClient(new FakeDfsClient())
        {
            OnListUsers = _ => Task.FromResult<IReadOnlyList<UserInfo>>([
                new UserInfo(AdminUser.Id, AdminUser.Username, false, new ValueList<string>())
            ]),
            OnSetUserDisabled = (_, _, _) =>
            {
                disableCalled = true;
                return Task.CompletedTask;
            }
        };

        using var shell = new AdminShellViewModel(
            client,
            AdminUser,
            onLogout: () => { },
            canManageRoles: true,
            canViewAudit: true,
            canViewCluster: false,
            hasAdminPanelAccess: true);

        Assert.False(shell.CanViewRepair);

        await shell.AdminPanelVm.LoadDataAsync();
        var selfUser = Assert.Single(shell.AdminPanelVm.Users, u => u.Id == AdminUser.Id);
        await ((AsyncRelayCommand)shell.AdminPanelVm.ToggleUserDisabledCommand).ExecuteAsync(selfUser);

        Assert.False(disableCalled);
        Assert.False(selfUser.Disabled);
        Assert.True(shell.AdminPanelVm.StatusIsError);
    }

    [Fact]
    public async Task TransferManager_DownloadFailure_PreservesExistingLocalFile_AndDisablesRetryWhileActive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dfs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var targetFile = Path.Combine(tempDir, "existing.txt");
        await File.WriteAllTextAsync(targetFile, "original-content");

        try
        {
            var client = new DelegatingDfsClient(new FakeDfsClient())
            {
                OnDownloadFile = async (_, dest, _, _) =>
                {
                    var partial = System.Text.Encoding.UTF8.GetBytes("corrupt");
                    await dest.WriteAsync(partial);
                    throw new IOException("simulated network drop");
                }
            };

            using var vm = new TransferManagerViewModel(client);
            vm.QueueNewDownload("/docs/existing.txt", "existing.txt", 100, version: 1, localFilePath: targetFile);

            var item = Assert.Single(vm.Transfers);

            // Wait for download attempt to fail
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (item.IsActive && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.True(item.IsFailed);
            Assert.True(File.Exists(targetFile));
            Assert.Equal("original-content", await File.ReadAllTextAsync(targetFile));
            Assert.Empty(Directory.GetFiles(tempDir, "*.part"));

            // RetryTransferCommand must be disabled while IsActive is true
            item.IsActive = true;
            Assert.False(vm.RetryTransferCommand.CanExecute(item));
            item.IsActive = false;
            Assert.True(vm.RetryTransferCommand.CanExecute(item));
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
    public async Task AuditLogViewModel_SupersededFilterLoad_IgnoresStaleResult()
    {
        var firstGate = new TaskCompletionSource<IReadOnlyList<AuditEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var client = new DelegatingDfsClient(new FakeDfsClient())
        {
            OnListAudit = (_, _, _, _, _) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    return firstGate.Task;
                }

                return Task.FromResult<IReadOnlyList<AuditEntry>>([
                    new AuditEntry(200, DateTime.UtcNow, "u-2", "file.delete", "/fresh.txt", true)
                ]);
            }
        };

        var vm = new AuditLogViewModel(client);
        var load1 = vm.LoadAuditAsync();
        var load2 = vm.LoadAuditAsync();

        await load2;

        // Now complete the older, stale request
        firstGate.SetResult([
            new AuditEntry(100, DateTime.UtcNow, "u-1", "file.read", "/stale.txt", true)
        ]);
        await load1;

        var entry = Assert.Single(vm.Entries);
        Assert.Equal(200, entry.Seq);
        Assert.Equal("/fresh.txt", entry.Target);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task UserShellViewModel_QuotaFailure_SetsErrorQuotaText_AndImplementsIDisposable()
    {
        var client = new DelegatingDfsClient(new FakeDfsClient())
        {
            OnGetWorkspaceInfo = _ => throw new InvalidOperationException("offline")
        };

        using var shell = new UserShellViewModel(client, RegularUser, onLogout: () => { });
        await shell.RefreshQuotaAsync();

        Assert.Equal("Không thể tải dung lượng", shell.QuotaText);
        Assert.IsAssignableFrom<IDisposable>(shell);
        Assert.IsAssignableFrom<IDisposable>(shell.FileBrowserVm);
        Assert.IsAssignableFrom<IDisposable>(shell.TransferManagerVm);
        Assert.IsAssignableFrom<IDisposable>(shell.TransferManagerVm.ConflictDialogVm);
    }

    [Fact]
    public async Task AsyncRelayCommand_InvokesErrorHandler_WhenDelegateThrows()
    {
        Exception? captured = null;
        var cmd = new AsyncRelayCommand(
            () => throw new InvalidOperationException("boom-handled"),
            onException: ex => captured = ex);

        await cmd.ExecuteAsync();

        Assert.NotNull(captured);
        Assert.Equal("boom-handled", captured!.Message);
        Assert.True(cmd.CanExecute(null));
    }

    [Fact]
    public async Task ConflictDialogViewModel_UsesAsyncRelayCommand_AndSerializesConcurrentOpens()
    {
        using var dialog = new ConflictDialogViewModel();
        Assert.IsType<AsyncRelayCommand>(dialog.ConfirmSaveAsCopyCommand);
        Assert.IsType<AsyncRelayCommand>(dialog.ConfirmReloadCommand);

        var firstTask = dialog.OpenAsync(new ConflictContext
        {
            FilePath = "/docs/a.txt",
            BaseVersion = 1,
            ServerVersion = 2
        });

        // Wait until first dialog is open
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!dialog.IsOpen && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal("/docs/a.txt", dialog.FilePath);

        // Second concurrent OpenAsync must wait rather than cancel the first
        var secondTask = dialog.OpenAsync(new ConflictContext
        {
            FilePath = "/docs/b.txt",
            BaseVersion = 3,
            ServerVersion = 4
        });

        await Task.Delay(50);
        Assert.False(firstTask.IsCompleted);
        Assert.Equal("/docs/a.txt", dialog.FilePath);

        // Cancel first -> second should now become active
        dialog.CancelCommand.Execute(null);
        await firstTask;

        deadline = DateTime.UtcNow.AddSeconds(2);
        while (dialog.FilePath != "/docs/b.txt" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal("/docs/b.txt", dialog.FilePath);
        dialog.CancelCommand.Execute(null);
        await secondTask;
    }

    [Fact]
    public async Task FileBrowserViewModel_BlocksUploadOnSharedRoot()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"dfs-drop-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempFile, "hello");
        try
        {
            var uploaded = false;
            using var vm = new FileBrowserViewModel(new FakeDfsClient(), RegularUser);
            vm.UploadRequested = (_, _, _, _, _) => uploaded = true;

            await vm.EnterSharedModeAsync();
            Assert.True(vm.IsViewingSharedRoot);

            vm.UploadDroppedFiles([tempFile]);

            Assert.False(uploaded);
            Assert.True(vm.NotificationIsError);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private sealed class DelegatingDfsClient(IDfsClient inner) : IDfsClient
    {
        public Func<string, string, CancellationToken, Task<LoginResponse>>? OnLogin { get; init; }
        public Func<string, string, CancellationToken, Task<UserRef>>? OnRegister { get; init; }
        public Func<CancellationToken, Task<WorkspaceInfo>>? OnGetWorkspaceInfo { get; init; }
        public Func<CancellationToken, Task<IReadOnlyList<RoleInfo>>>? OnListRoles { get; init; }
        public Func<CancellationToken, Task<IReadOnlyList<UserInfo>>>? OnListUsers { get; init; }
        public Func<string, bool, CancellationToken, Task>? OnSetUserDisabled { get; init; }
        public Func<string, Stream, int, CancellationToken, Task>? OnDownloadFile { get; init; }
        public Func<DateTime?, DateTime?, string?, int, CancellationToken, Task<IReadOnlyList<AuditEntry>>>? OnListAudit { get; init; }

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
            => OnLogin is not null ? OnLogin(username, password, cancellationToken) : inner.LoginAsync(username, password, cancellationToken);

        public Task LogoutAsync(CancellationToken cancellationToken = default) => inner.LogoutAsync(cancellationToken);
        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken cancellationToken = default) => inner.ListDirAsync(path, cancellationToken);
        public Task<ItemInfo> StatAsync(string path, CancellationToken cancellationToken = default) => inner.StatAsync(path, cancellationToken);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken cancellationToken = default) => inner.ListVersionsAsync(path, cancellationToken);
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken cancellationToken = default) => inner.CreateFolderAsync(path, cancellationToken);
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken cancellationToken = default) => inner.RenameAsync(path, newName, cancellationToken);
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken cancellationToken = default) => inner.MoveAsync(path, newParentPath, cancellationToken);
        public Task DeleteItemAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteItemAsync(path, cancellationToken);
        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken cancellationToken = default) => inner.UploadFileAsync(path, content, baseVersion, cancellationToken);

        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken cancellationToken = default)
            => OnDownloadFile is not null ? OnDownloadFile(path, destination, version, cancellationToken) : inner.DownloadFileAsync(path, destination, version, cancellationToken);

        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken cancellationToken = default) => inner.CreateUserAsync(username, password, cancellationToken);

        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default)
            => OnListUsers is not null ? OnListUsers(cancellationToken) : inner.ListUsersAsync(cancellationToken);

        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken cancellationToken = default)
            => OnSetUserDisabled is not null ? OnSetUserDisabled(userId, disabled, cancellationToken) : inner.SetUserDisabledAsync(userId, disabled, cancellationToken);

        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken cancellationToken = default) => inner.ResetPasswordAsync(userId, newPassword, cancellationToken);
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken cancellationToken = default) => inner.CreateGroupAsync(name, cancellationToken);
        public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => inner.DeleteGroupAsync(groupId, cancellationToken);
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default) => inner.ListGroupsAsync(cancellationToken);
        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken cancellationToken = default) => inner.SetGroupMemberAsync(groupId, userId, member, cancellationToken);
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => inner.CreateRoleAsync(name, scope, permissions, cancellationToken);

        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default)
            => OnListRoles is not null ? OnListRoles(cancellationToken) : inner.ListRolesAsync(cancellationToken);

        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => inner.UpdateRoleAsync(roleId, permissions, cancellationToken);
        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken cancellationToken = default) => inner.CreateGrantAsync(roleId, subjectType, subjectId, path, cancellationToken);
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken cancellationToken = default) => inner.ListGrantsAsync(path, subjectId, cancellationToken);
        public Task RevokeGrantAsync(string grantId, CancellationToken cancellationToken = default) => inner.RevokeGrantAsync(grantId, cancellationToken);

        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken cancellationToken = default)
            => OnListAudit is not null ? OnListAudit(from, to, userId, limit, cancellationToken) : inner.ListAuditAsync(from, to, userId, limit, cancellationToken);

        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken cancellationToken = default) => inner.ClusterStatusAsync(cancellationToken);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken cancellationToken = default) => inner.ClusterStatusDetailsAsync(cancellationToken);
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken cancellationToken = default) => inner.GetReplicationStatusAsync(fileId, version, cancellationToken);

        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken cancellationToken = default)
            => OnGetWorkspaceInfo is not null ? OnGetWorkspaceInfo(cancellationToken) : inner.GetWorkspaceInfoAsync(cancellationToken);

        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken cancellationToken = default) => inner.ListSharedWithMeAsync(cancellationToken);
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken cancellationToken = default) => inner.ListShareTargetsAsync(cancellationToken);
        public Task<OrganizationInfo> CreateOrganizationAsync(string name, string slug, CancellationToken cancellationToken = default) => inner.CreateOrganizationAsync(name, slug, cancellationToken);
        public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => inner.ListOrganizationsAsync(cancellationToken);
        public Task DeleteOrganizationAsync(string organizationId, CancellationToken cancellationToken = default) => inner.DeleteOrganizationAsync(organizationId, cancellationToken);
        public Task SetOrganizationMemberAsync(string organizationId, string userId, bool member, CancellationToken cancellationToken = default) => inner.SetOrganizationMemberAsync(organizationId, userId, member, cancellationToken);

        public Task<UserRef> RegisterAsync(string username, string password, CancellationToken cancellationToken = default)
            => OnRegister is not null ? OnRegister(username, password, cancellationToken) : inner.RegisterAsync(username, password, cancellationToken);

        public Task<long> UpdateWorkspaceQuotaAsync(string userId, long quotaLimitBytes, CancellationToken cancellationToken = default) => inner.UpdateWorkspaceQuotaAsync(userId, quotaLimitBytes, cancellationToken);
    }
}
