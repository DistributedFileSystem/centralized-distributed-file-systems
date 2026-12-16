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
using Dfs.Shared.Security;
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

    [Fact]
    public async Task LoadAuditAsync_WhenRefreshFailsAfterSuccess_ClearsStaleEntriesAndShowsErrorState()
    {
        var shouldFail = false;
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
        {
            if (shouldFail)
                return Task.FromException<IReadOnlyList<AuditEntry>>(new DfsException(ErrorCode.Unavailable, "internal node down"));

            return Task.FromResult<IReadOnlyList<AuditEntry>>(
            [
                new(50, DateTime.UtcNow, "u-admin", "CreateRole", "r-custom", true)
            ]);
        });

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();
        Assert.Single(vm.Entries);
        Assert.False(vm.IsLoadErrorState);

        shouldFail = true;
        await vm.LoadAuditAsync();

        Assert.Empty(vm.Entries);
        Assert.Empty(vm.FilteredEntries);
        Assert.True(vm.IsLoadErrorState);
        Assert.True(vm.StatusIsError);
        Assert.DoesNotContain("internal node down", vm.StatusMessage);
    }

    [Fact]
    public async Task LoadAuditAsync_RebuildingUserOptionsWithTransientNull_PreservesSelectedUserFilter()
    {
        var capturedUsers = new List<string?>();
        var users = new List<UserInfo>
        {
            new("u-01", "admin", false, new ValueList<string>()),
            new("u-02", "alice", false, new ValueList<string>())
        };

        var stub = new AuditStubClient(
            _fakeClient,
            (_, _, userId, _) =>
            {
                capturedUsers.Add(userId);
                return Task.FromResult<IReadOnlyList<AuditEntry>>(
                [
                    new(60, DateTime.UtcNow, "u-02", "CreateUpload", "/projects/a.txt", true)
                ]);
            },
            onListUsers: () => Task.FromResult<IReadOnlyList<UserInfo>>(users));

        var vm = new AuditLogViewModel(stub);
        // Simulate Avalonia ComboBox TwoWay binding pushing null when ItemsSource is cleared
        vm.UserFilterOptions.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                vm.SelectedUserOption = null;
            }
        };

        await vm.LoadAuditAsync();
        var aliceOption = vm.UserFilterOptions.Single(o => o.UserId == "u-02");
        vm.SelectedUserOption = aliceOption;

        await vm.LoadAuditAsync();
        Assert.Equal("u-02", vm.UserFilter);
        Assert.Equal("u-02", vm.SelectedUserOption?.UserId);

        await vm.LoadAuditAsync();
        Assert.Equal("u-02", capturedUsers[^1]);
    }

    [Fact]
    public async Task LoadAuditAsync_OnErrors_DisplaysFriendlyMessagesWithoutRawExceptionDetails()
    {
        var rawSecretDetail = "SQLITE_CORRUPT_INTERNAL_DETAIL_999";
        var cases = new Exception[]
        {
            new DfsException(ErrorCode.Unauthorized, rawSecretDetail),
            new DfsException(ErrorCode.Unavailable, rawSecretDetail),
            new DfsException(ErrorCode.BadRequest, rawSecretDetail),
            new DfsException(ErrorCode.Internal, rawSecretDetail),
            new IOException(rawSecretDetail),
            new InvalidOperationException(rawSecretDetail)
        };

        foreach (var ex in cases)
        {
            var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
                Task.FromException<IReadOnlyList<AuditEntry>>(ex));
            var vm = new AuditLogViewModel(stub);
            await vm.LoadAuditAsync();

            Assert.True(vm.StatusIsError);
            Assert.True(vm.IsLoadErrorState);
            Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
            Assert.DoesNotContain(rawSecretDetail, vm.StatusMessage);
        }
    }

    [Fact]
    public async Task LoadAuditAsync_NonFakeClientNotSupported_ShowsErrorInsteadOfDemoData()
    {
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) =>
            Task.FromException<IReadOnlyList<AuditEntry>>(new NotSupportedException("not supported")));

        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        Assert.Empty(vm.Entries);
        Assert.True(vm.IsLoadErrorState);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public async Task ActionFilterAndDisplay_MapsOpenToDownloadAndFiltersByCategory()
    {
        var now = DateTime.UtcNow;
        var entries = new[]
        {
            new AuditEntry(1, now, "u-01", "Open", "/docs/spec.pdf (v2)", true),
            new AuditEntry(2, now, "u-01", "CreateUpload", "/docs/spec.pdf", true),
            new AuditEntry(3, now, "u-01", "Login", "session", false),
            new AuditEntry(4, now, "u-01", "CreateGrant", "/docs", true)
        };
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) => Task.FromResult<IReadOnlyList<AuditEntry>>(entries));
        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        var openItem = vm.Entries.Single(e => e.Action == "Open");
        Assert.Equal("Download", openItem.ActionDisplay);
        Assert.Equal("Download (Open)", openItem.ActionTooltip);

        vm.SelectedActionFilter = vm.ActionFilterOptions.Single(o => o.Key == "download");
        Assert.Single(vm.FilteredEntries);
        Assert.Equal("Open", vm.FilteredEntries.Single().Action);
        Assert.True(vm.HasActiveFilters);

        vm.SelectedActionFilter = vm.ActionFilterOptions.Single(o => o.Key == "auth");
        Assert.Single(vm.FilteredEntries);
        Assert.Equal("Login", vm.FilteredEntries.Single().Action);

        vm.SelectedActionFilter = vm.ActionFilterOptions.Single(o => o.Key == "all");
        vm.SearchKeyword = "download";
        Assert.Single(vm.FilteredEntries);
        Assert.Equal("Open", vm.FilteredEntries.Single().Action);
    }

    [Fact]
    public async Task SelectedEntry_ParsesDetailsJsonWithDataNodesAndChunks()
    {
        var details = """
            {
              "leaderNodeId": "m1",
              "filePath": "/home/nguyen1/demo.pdf",
              "version": 2,
              "fileSize": 6710886,
              "chunkCount": 2,
              "dataNodes": ["ds-1 (100.64.0.2:7001)", "ds-3 (100.64.0.3:7001)"],
              "chunks": [
                { "index": 0, "chunkId": "ck-1111222233334444", "size": 4194304, "sha256": "abcdef1234567890", "servers": ["ds-1 (100.64.0.2:7001)", "ds-3 (100.64.0.3:7001)"] }
              ]
            }
            """;
        var entries = new[] { new AuditEntry(18, DateTime.UtcNow, "u-02", "Open", "/home/nguyen1/demo.pdf (v2)", true, details) };
        var stub = new AuditStubClient(_fakeClient, (_, _, _, _) => Task.FromResult<IReadOnlyList<AuditEntry>>(entries));
        var vm = new AuditLogViewModel(stub);
        await vm.LoadAuditAsync();

        Assert.False(vm.IsDetailOpen);
        vm.SelectedEntry = vm.Entries[0];
        Assert.True(vm.IsDetailOpen);
        Assert.Equal("m1", vm.SelectedEntry.LeaderNode);
        Assert.Contains("ds-1", vm.SelectedEntry.DataNodesSummary);
        Assert.Single(vm.SelectedEntry.ChunkDetails);
        Assert.True(vm.SelectedEntry.HasPrettyDetailsJson);

        vm.CloseDetailCommand.Execute(null);
        Assert.False(vm.IsDetailOpen);
    }

    [Theory]
    [InlineData(true, false, false, true)]   // Admin -> AdminShell
    [InlineData(false, true, false, true)]   // Auditor -> AdminShell (Audit view)
    [InlineData(false, false, true, true)]   // ClusterView only -> AdminShell
    [InlineData(false, false, false, false)] // Regular user -> UserShell
    public async Task MainViewModel_LoginRouting_EnforcesPermissionsForAdminAuditorAndRegularUser(
        bool isAdmin,
        bool isAuditor,
        bool hasClusterOnly,
        bool expectAdminShell)
    {
        var roles = new List<string>();
        var permissions = new List<string>();
        if (isAdmin)
        {
            roles.Add(BuiltInRoles.Admin);
            permissions.AddRange([Permission.UserManage, Permission.GroupManage, Permission.RoleManage, Permission.ClusterView, Permission.AuditView]);
        }
        if (isAuditor)
        {
            roles.Add(BuiltInRoles.Auditor);
            permissions.AddRange([Permission.ClusterView, Permission.AuditView]);
        }
        if (hasClusterOnly)
        {
            permissions.Add(Permission.ClusterView);
        }

        var stub = new AuditStubClient(
            _fakeClient,
            (_, _, _, _) => Task.FromResult<IReadOnlyList<AuditEntry>>([]),
            onLogin: (u, _) => Task.FromResult(new LoginResponse(
                "req-1",
                "s-token",
                DateTime.UtcNow.AddHours(8),
                new UserRef("u-1", u),
                new ValueList<string>(roles),
                new ValueList<string>(permissions))));

        using var mainVm = new MainViewModel(stub);
        mainVm.LoginVm.Username = "tester";
        mainVm.LoginVm.Password = "pass";

        await ((AsyncRelayCommand)mainVm.LoginVm.LoginCommand).ExecuteAsync(null);

        if (expectAdminShell)
        {
            var adminShell = Assert.IsType<AdminShellViewModel>(mainVm.CurrentPage);
            if (isAuditor && !isAdmin)
            {
                Assert.False(adminShell.HasAdminPanelAccess);
                Assert.Equal("AUDITOR", adminShell.RoleBadgeText);
                Assert.Same(adminShell.AuditLogVm, adminShell.CurrentPage);
            }
        }
        else
        {
            Assert.IsType<UserShellViewModel>(mainVm.CurrentPage);
        }
    }

    private sealed class AuditStubClient(
        IDfsClient inner,
        Func<DateTime?, DateTime?, string?, int, Task<IReadOnlyList<AuditEntry>>> onListAudit,
        Func<Task<IReadOnlyList<UserInfo>>>? onListUsers = null,
        Func<string, string, Task<LoginResponse>>? onLogin = null) : IDfsClient
    {
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken ct = default)
            => onListAudit(from, to, userId, limit);

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default)
            => onLogin is not null ? onLogin(username, password) : inner.LoginAsync(username, password, ct);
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
        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken ct = default) => inner.ClusterStatusAsync(ct);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken ct = default) => inner.ClusterStatusDetailsAsync(ct);
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken ct = default) => inner.GetReplicationStatusAsync(fileId, version, ct);
        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken ct = default) => inner.GetWorkspaceInfoAsync(ct);
        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken ct = default) => inner.ListSharedWithMeAsync(ct);
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken ct = default) => inner.ListShareTargetsAsync(ct);
    }
}
