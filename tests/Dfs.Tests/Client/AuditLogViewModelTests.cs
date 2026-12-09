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

public sealed class AuditLogViewModelTests
{
    private readonly FakeDfsClient _fakeClient = new();

    [Fact]
    public async Task LoadAuditAsync_WithFallback_LoadsEntriesSortedDescending()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var vm = new AuditLogViewModel(_fakeClient);

        await vm.LoadAuditAsync();

        Assert.NotEmpty(vm.Entries);
        var list = vm.FilteredEntries.ToList();
        for (int i = 0; i < list.Count - 1; i++)
        {
            Assert.True(list[i].Seq > list[i + 1].Seq);
        }
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task LoadAuditAsync_PassesFiltersAndStatusFilterUpdatesCounts()
    {
        DateTime? capturedFrom = null;
        DateTime? capturedTo = null;
        string? capturedUser = null;
        int capturedLimit = 0;

        var stub = new AuditStubClient(_fakeClient, (from, to, userId, limit) =>
        {
            capturedFrom = from;
            capturedTo = to;
            capturedUser = userId;
            capturedLimit = limit;
            return Task.FromResult<IReadOnlyList<AuditEntry>>(
            [
                new(10, DateTime.UtcNow, "u-alice", "CreateUpload", "/projects/a.txt", true),
                new(11, DateTime.UtcNow, "u-guest", "DeleteItem", "/projects/secret.txt", false),
                new(12, DateTime.UtcNow, "u-alice", "Login", "session", true)
            ]);
        });

        var vm = new AuditLogViewModel(stub)
        {
            UserFilter = "u-alice",
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 7),
            SelectedLimit = 500
        };

        await vm.LoadAuditAsync();

        Assert.NotNull(capturedFrom);
        Assert.NotNull(capturedTo);
        Assert.Equal("u-alice", capturedUser);
        Assert.Equal(500, capturedLimit);
        Assert.Equal("3", vm.TotalCountText);
        Assert.Equal("2", vm.AllowedCountText);
        Assert.Equal("1", vm.DeniedCountText);

        vm.StatusFilter = "denied";
        Assert.Single(vm.FilteredEntries);
        Assert.Equal("DENIED", vm.FilteredEntries.First().ResultText);

        vm.StatusFilter = "allowed";
        Assert.Equal(2, vm.FilteredEntries.Count());
    }

    [Fact]
    public async Task LoadAuditAsync_FromDateAfterToDate_ShowsValidationErrorWithoutCallingClient()
    {
        bool called = false;
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
        {
            called = true;
            return Task.FromResult<IReadOnlyList<AuditEntry>>([]);
        });

        var vm = new AuditLogViewModel(stub)
        {
            FromDate = new DateTime(2026, 12, 10),
            ToDate = new DateTime(2026, 12, 1)
        };
        await vm.LoadAuditAsync();

        Assert.False(called);
        Assert.True(vm.HasStatus);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public async Task LoadAuditAsync_WhenForbidden_DisplaysPermissionError()
    {
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
            Task.FromException<IReadOnlyList<AuditEntry>>(new DfsException(ErrorCode.Forbidden, "Missing audit.view")));

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        Assert.True(vm.HasStatus);
        Assert.True(vm.StatusIsError);
        Assert.Contains("audit.view", vm.StatusMessage);
        Assert.True(vm.IsEmpty);
        Assert.True(vm.IsLoadErrorState);
        Assert.False(vm.IsNoEntriesEmptyState);
        Assert.False(vm.IsFilterEmptyState);
    }

    [Fact]
    public async Task LoadAuditAsync_DistinguishesNoEntriesAndFilterEmptyStates()
    {
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>([]));

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        Assert.True(vm.IsNoEntriesEmptyState);
        Assert.False(vm.IsFilterEmptyState);
        Assert.False(vm.IsLoadErrorState);

        vm.UserFilter = "u-missing";
        await vm.LoadAuditAsync();

        Assert.True(vm.IsFilterEmptyState);
        Assert.False(vm.IsNoEntriesEmptyState);
        Assert.False(vm.IsLoadErrorState);
    }

    [Fact]
    public async Task AdminShellViewModel_NavigateAuditLogCommand_OpensAuditLogViewAndHighlightsButton()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var shell = new AdminShellViewModel(_fakeClient, new UserRef("u-demo", "demo"), () => { });

        shell.NavigateAuditLogCommand.Execute(null);

        Assert.Same(shell.AuditLogVm, shell.CurrentPage);
        Assert.Equal("audit", shell.ActiveSection);
        Assert.Equal("#7C3AED", shell.AuditLogButtonBackground);
    }

    [Fact]
    public async Task AdminShellViewModel_AuditorPermissions_HidesAdminTabsAndOpensAuditLog()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var auditorShell = new AdminShellViewModel(
            _fakeClient,
            new UserRef("u-auditor", "auditor"),
            () => { },
            canManageRoles: false,
            canViewAudit: true,
            canViewCluster: true,
            hasAdminPanelAccess: false);

        Assert.False(auditorShell.HasAdminPanelAccess);
        Assert.True(auditorShell.CanViewAudit);
        Assert.True(auditorShell.CanViewCluster);
        Assert.Equal("AUDITOR", auditorShell.RoleBadgeText);
        Assert.Same(auditorShell.AuditLogVm, auditorShell.CurrentPage);
        Assert.Equal("audit", auditorShell.ActiveSection);

        var noAuditShell = new AdminShellViewModel(
            _fakeClient,
            new UserRef("u-admin", "admin"),
            () => { },
            canManageRoles: true,
            canViewAudit: false,
            canViewCluster: true,
            hasAdminPanelAccess: true);

        noAuditShell.NavigateAuditLogCommand.Execute(null);
        Assert.NotSame(noAuditShell.AuditLogVm, noAuditShell.CurrentPage);
    }

    [Fact]
    public async Task LoadAuditAsync_ResolvesUsernamesAndDropdownSelectsUserId()
    {
        string? capturedUser = null;
        var users = new List<UserInfo>
        {
            new("u-01", "admin", false, new ValueList<string>()),
            new("u-02", "alice", false, new ValueList<string>())
        };

        var stub = new AuditStubClient(
            _fakeClient,
            (_, _, userId, _) =>
            {
                capturedUser = userId;
                return Task.FromResult<IReadOnlyList<AuditEntry>>(
                [
                    new(20, DateTime.UtcNow, "u-02", "CreateUpload", "/projects/spec.pdf", true),
                    new(19, DateTime.UtcNow, "u-01", "DeleteItem", "/projects/old.txt", false)
                ]);
            },
            onListUsers: () => Task.FromResult<IReadOnlyList<UserInfo>>(users));

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        var aliceEntry = vm.Entries.First(e => e.UserId == "u-02");
        Assert.Equal("alice", aliceEntry.UserDisplay);
        Assert.Equal("alice (u-02)", aliceEntry.UserTooltip);

        var aliceOption = vm.UserFilterOptions.Single(o => o.UserId == "u-02");
        Assert.Equal("alice (u-02)", aliceOption.DisplayLabel);

        vm.SelectedUserOption = aliceOption;
        Assert.Equal("u-02", vm.UserFilter);

        await vm.LoadAuditAsync();
        Assert.Equal("u-02", capturedUser);
    }

    [Fact]
    public async Task LoadAuditAsync_WhenListUsersForbidden_StillLoadsAndPopulatesUserOptions()
    {
        var stub = new AuditStubClient(
            _fakeClient,
            (_, _, _, _) => Task.FromResult<IReadOnlyList<AuditEntry>>(
            [
                new(30, DateTime.UtcNow, "u-guest", "CreateUpload", "/projects/a.txt", false)
            ]),
            onListUsers: () => Task.FromException<IReadOnlyList<UserInfo>>(new DfsException(ErrorCode.Forbidden, "No user.manage")));

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        Assert.Single(vm.Entries);
        Assert.Equal("u-guest", vm.Entries[0].UserDisplay);
        Assert.Contains(vm.UserFilterOptions, o => o.UserId == "u-guest");
        Assert.False(vm.IsLoadErrorState);
    }

    [Fact]
    public async Task SearchKeywordAndStatusFilter_PreserveLoadedCountersAndFilterInstantaneously()
    {
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>(
            [
                new(10, DateTime.UtcNow, "u-alice", "CreateUpload", "/projects/report.pdf", true),
                new(11, DateTime.UtcNow, "u-guest", "DeleteItem", "/finance/salaries.xlsx", false),
                new(12, DateTime.UtcNow, "u-admin", "CreateGrant", "/projects/alpha", true)
            ]));

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        vm.StatusFilter = "denied";
        Assert.Equal("1", vm.TotalCountText);
        Assert.Equal("3", vm.LoadedCountText);
        Assert.Equal("2", vm.AllowedCountText);
        Assert.Equal("1", vm.DeniedCountText);

        vm.StatusFilter = "all";
        vm.SearchKeyword = "DeleteItem";
        Assert.Single(vm.FilteredEntries);
        Assert.Equal(11, vm.FilteredEntries.First().Seq);

        vm.SearchKeyword = "nonexistent-keyword";
        Assert.Empty(vm.FilteredEntries);
        Assert.True(vm.IsFilterEmptyState);
        Assert.False(vm.IsNoEntriesEmptyState);
    }

    private sealed class AuditStubClient(
        IDfsClient inner,
        Func<DateTime?, DateTime?, string?, int, Task<IReadOnlyList<AuditEntry>>> onListAudit,
        Func<Task<IReadOnlyList<UserInfo>>>? onListUsers = null) : IDfsClient
    {
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken ct = default)
            => onListAudit(from, to, userId, limit);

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
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken ct = default) => onListUsers is not null ? onListUsers() : inner.ListUsersAsync(ct);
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
        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken ct = default) => inner.ClusterStatusAsync(ct);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken ct = default) => inner.ClusterStatusDetailsAsync(ct);
    }
}
