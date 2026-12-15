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

namespace Dfs.Tests.Client;

public class AdminPanelViewModelTests
{
    private readonly FakeDfsClient _client = new();

    [Fact]
    public void AdminPanelViewModel_InitialState_LoadsFallbackSamples()
    {
        var vm = new AdminPanelViewModel(_client);

        Assert.NotEmpty(vm.Users);
        Assert.NotEmpty(vm.Groups);
        Assert.NotEmpty(vm.Grants);
        Assert.NotNull(vm.SelectedGroup);
        Assert.True(vm.TotalUsersCount > 0);
        Assert.True(vm.IsUsersTabSelected);
        Assert.False(vm.IsGroupsTabSelected);
        Assert.False(vm.IsGrantsTabSelected);
    }

    [Fact]
    public void AdminPanelViewModel_SearchUserQuery_FiltersUsers()
    {
        var vm = new AdminPanelViewModel(_client);
        Assert.Equal(vm.Users.Count, vm.FilteredUsers.Count());

        vm.SearchUserQuery = "tan";
        var filtered = vm.FilteredUsers.ToList();

        Assert.Single(filtered);
        Assert.Equal("tan.phan", filtered[0].Username);

        vm.SearchUserQuery = "nonexistent_user_xyz";
        Assert.Empty(vm.FilteredUsers);
    }

    [Fact]
    public void AdminPanelViewModel_SearchGroupQuery_FiltersGroups()
    {
        var vm = new AdminPanelViewModel(_client);
        Assert.Equal(vm.Groups.Count, vm.FilteredGroups.Count());

        vm.SearchGroupQuery = "Guests";
        var filtered = vm.FilteredGroups.ToList();

        Assert.Single(filtered);
        Assert.Equal("Guests", filtered[0].Name);
    }

    [Fact]
    public void AdminPanelViewModel_SelectedTabIndex_ChangesTabSelection()
    {
        var vm = new AdminPanelViewModel(_client);

        vm.SelectedTabIndex = 1;
        Assert.False(vm.IsUsersTabSelected);
        Assert.True(vm.IsGroupsTabSelected);
        Assert.False(vm.IsGrantsTabSelected);

        vm.SelectedTabIndex = 2;
        Assert.False(vm.IsUsersTabSelected);
        Assert.False(vm.IsGroupsTabSelected);
        Assert.True(vm.IsGrantsTabSelected);
    }

    [Fact]
    public void AdminPanelViewModel_CreateUserCommand_AddsUser()
    {
        var vm = new AdminPanelViewModel(_client);
        var initialCount = vm.Users.Count;

        vm.OpenCreateUserDialogCommand.Execute(null);
        Assert.True(vm.IsCreateUserDialogOpen);

        vm.NewUsername = "new_operator";
        vm.NewUserPassword = "Password123!";
        vm.NewUserGroup = "Team A";

        vm.ConfirmCreateUserCommand.Execute(null);

        Assert.False(vm.IsCreateUserDialogOpen);
        Assert.Equal(initialCount + 1, vm.Users.Count);
        Assert.Contains(vm.Users, u => u.Username == "new_operator");
        Assert.False(vm.StatusIsError);
    }

    [Fact]
    public void AdminPanelViewModel_CreateUserCommand_EmptyCredentials_SetsErrorStatus()
    {
        var vm = new AdminPanelViewModel(_client);
        var initialCount = vm.Users.Count;

        vm.OpenCreateUserDialogCommand.Execute(null);
        vm.NewUsername = "";
        vm.NewUserPassword = "";

        vm.ConfirmCreateUserCommand.Execute(null);

        Assert.Equal(initialCount, vm.Users.Count);
        Assert.True(vm.StatusIsError);
        Assert.Contains("không được để trống", vm.StatusMessage);
    }

    [Fact]
    public void AdminPanelViewModel_ToggleUserDisabledCommand_TogglesState()
    {
        var vm = new AdminPanelViewModel(_client);
        var activeUser = vm.Users.First(u => !u.Disabled);

        vm.ToggleUserDisabledCommand.Execute(activeUser);

        Assert.True(activeUser.Disabled);
        Assert.False(vm.StatusIsError);

        vm.ToggleUserDisabledCommand.Execute(activeUser);
        Assert.False(activeUser.Disabled);
    }

    [Fact]
    public void AdminPanelViewModel_CreateGroupCommand_AddsGroup()
    {
        var vm = new AdminPanelViewModel(_client);
        var initialCount = vm.Groups.Count;

        vm.OpenCreateGroupDialogCommand.Execute(null);
        Assert.True(vm.IsCreateGroupDialogOpen);

        vm.NewGroupName = "DevOps";
        vm.ConfirmCreateGroupCommand.Execute(null);

        Assert.False(vm.IsCreateGroupDialogOpen);
        Assert.Equal(initialCount + 1, vm.Groups.Count);
        Assert.Equal("DevOps", vm.Groups[0].Name);
    }

    [Fact]
    public void AdminPanelViewModel_AddAndRemoveMember_UpdatesGroup()
    {
        var vm = new AdminPanelViewModel(_client);
        var group = vm.Groups.First();
        vm.SelectedGroup = group;

        vm.OpenAddMemberDialogCommand.Execute(group);
        Assert.True(vm.IsAddMemberDialogOpen);

        vm.AddMemberUsername = "john.doe";
        vm.ConfirmAddMemberCommand.Execute(null);

        Assert.False(vm.IsAddMemberDialogOpen);
        Assert.Contains("john.doe", group.Members);

        vm.RemoveMemberCommand.Execute("john.doe");
        Assert.DoesNotContain("john.doe", group.Members);
    }

    [Fact]
    public void AdminPanelViewModel_CreateGrantAndRevoke_UpdatesGrantsList()
    {
        var vm = new AdminPanelViewModel(_client);
        var initialCount = vm.Grants.Count;

        vm.OpenCreateGrantDialogCommand.Execute(null);
        Assert.True(vm.IsCreateGrantDialogOpen);

        vm.GrantSubjectType = "User";
        vm.GrantSubjectId = "tan.phan";
        vm.GrantRoleId = BuiltInRoles.Admin;
        vm.GrantPath = "/system";

        vm.ConfirmCreateGrantCommand.Execute(null);

        Assert.False(vm.IsCreateGrantDialogOpen);
        Assert.Equal(initialCount + 1, vm.Grants.Count);
        var addedGrant = vm.Grants[0];
        Assert.Equal(BuiltInRoles.Admin, addedGrant.RoleId);

        vm.RevokeGrantCommand.Execute(addedGrant);
        Assert.True(vm.IsRevokeGrantConfirmOpen);
        Assert.Same(addedGrant, vm.PendingRevokeGrant);
        Assert.Contains(addedGrant, vm.Grants);

        vm.ConfirmRevokeGrantCommand.Execute(null);
        Assert.False(vm.IsRevokeGrantConfirmOpen);
        Assert.Equal(initialCount, vm.Grants.Count);
        Assert.DoesNotContain(addedGrant, vm.Grants);
    }

    [Fact]
    public async Task AdminPanelViewModel_AddMemberAndCreateGrant_SendRealIdsAndResolveDisplayNames()
    {
        var stub = new AdminStubClient(_client);
        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        // 1. Add member sends User.Id (not username) and displays "alice (u-02)"
        var group = vm.Groups.Single(g => g.Id == "g-01");
        vm.SelectedGroup = group;
        vm.OpenAddMemberDialogCommand.Execute(group);
        vm.SelectedMemberToAdd = vm.Users.Single(u => u.Id == "u-02");
        vm.ConfirmAddMemberCommand.Execute(null);
        await Task.Delay(50);

        Assert.Equal(("g-01", "u-02", true), stub.LastSetGroupMember);
        Assert.Contains(group.MemberItems, m => m.Id == "u-02" && m.DisplayLabel == "alice (u-02)");

        // 2. Grant with Group subject + System role sends Group.Id and path = null
        vm.OpenCreateGrantDialogCommand.Execute(null);
        await Task.Delay(50);
        vm.GrantSubjectType = "Group";
        vm.SelectedGrantSubject = vm.GrantSubjectOptions.Single(o => o.Id == "g-01");
        vm.SelectedGrantRole = vm.RoleEditorVm.Roles.Single(r => r.Id == BuiltInRoles.AuditorId);

        Assert.False(vm.IsGrantPathEnabled);
        Assert.Equal("", vm.GrantPath);

        vm.ConfirmCreateGrantCommand.Execute(null);
        await Task.Delay(50);

        Assert.Equal((BuiltInRoles.AuditorId, SubjectType.Group, "g-01", (string?)null), stub.LastCreateGrant);
        Assert.Equal("Auditor", vm.Grants[0].RoleDisplay);
        Assert.Contains("Team A (g-01)", vm.Grants[0].SubjectDisplay);
    }

    [Fact]
    public async Task AdminPanelViewModel_CreateUserWithGroup_CallsSetGroupMemberOnBackend()
    {
        var stub = new AdminStubClient(_client);
        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        vm.OpenCreateUserDialogCommand.Execute(null);
        vm.NewUsername = "bob";
        vm.NewUserPassword = "Secret123!";
        vm.SelectedCreateUserGroup = vm.CreateUserGroupOptions.Single(o => o.Id == "g-01");

        vm.ConfirmCreateUserCommand.Execute(null);
        await Task.Delay(50);

        Assert.Equal(("g-01", "u-created", true), stub.LastSetGroupMember);
        Assert.Contains(vm.Users, u => u.Username == "bob" && u.GroupsText == "Team A");
    }

    [Fact]
    public async Task AdminPanelViewModel_LoadDataAsync_OnRealError_DoesNotShowFallbackSamples()
    {
        var stub = new AdminStubClient(_client) { ThrowOnListUsers = true };
        var vm = new AdminPanelViewModel(stub);
        Assert.Empty(vm.Users);

        await vm.LoadDataAsync();

        Assert.True(vm.StatusIsError);
        Assert.Empty(vm.Users);
        Assert.Empty(vm.Groups);
        Assert.Empty(vm.Grants);
        Assert.True(vm.IsUsersEmpty);
    }

    [Fact]
    public async Task AdminPanelViewModel_LoadDataAsync_PartialFailure_LeavesFailedCollectionsEmpty()
    {
        var stub = new AdminStubClient(_client) { ThrowOnListGroups = true };
        var vm = new AdminPanelViewModel(stub);
        Assert.Empty(vm.Groups);
        Assert.Empty(vm.Grants);

        await vm.LoadDataAsync();

        Assert.True(vm.StatusIsError);
        // Real users loaded, failed groups/grants stay empty without fake fallback data
        Assert.Equal(2, vm.Users.Count);
        Assert.Empty(vm.Groups);
        Assert.Empty(vm.Grants);
        Assert.Null(vm.SelectedGroup);
        Assert.True(vm.IsGroupsEmpty);
        Assert.True(vm.IsGrantsEmpty);
    }

    [Fact]
    public async Task AdminPanelViewModel_RevokeGrant_RejectsInheritedGrant()
    {
        var vm = new AdminPanelViewModel(_client);
        var inheritedGrant = new UiGrantItem(
            "gr-inh",
            "Viewer",
            "Group: Guests",
            "/projects/dfs",
            inherit: true,
            source: "Kế thừa từ /projects");
        vm.Grants.Add(inheritedGrant);

        vm.RevokeGrantCommand.Execute(inheritedGrant);
        await Task.Delay(30);

        Assert.False(vm.IsRevokeGrantConfirmOpen);
        Assert.Contains(inheritedGrant, vm.Grants);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public async Task AdminPanelViewModel_GrantSubjectTypeSwitchToEmptyGroups_ClearsGrantSubjectId()
    {
        var stub = new AdminStubClient(_client) { ReturnEmptyGroups = true };
        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        vm.OpenCreateGrantDialogCommand.Execute(null);
        await Task.Delay(50);

        Assert.Equal("User", vm.GrantSubjectType);
        Assert.Equal("u-01", vm.GrantSubjectId);

        vm.GrantSubjectType = "Group";
        Assert.Null(vm.SelectedGrantSubject);
        Assert.Equal("", vm.GrantSubjectId);

        vm.ConfirmCreateGrantCommand.Execute(null);
        await Task.Delay(50);

        Assert.Null(stub.LastCreateGrant);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public async Task AdminPanelViewModel_ToggleUserAndGroupMembership_UpdatesStatsAndGroupsText()
    {
        var stub = new AdminStubClient(_client);
        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        var changedProps = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null) changedProps.Add(e.PropertyName);
        };

        var alice = vm.Users.Single(u => u.Id == "u-02");
        Assert.Equal(2, vm.ActiveUsersCount);
        Assert.Equal(0, vm.DisabledUsersCount);

        vm.ToggleUserDisabledCommand.Execute(alice);
        await Task.Delay(50);

        Assert.Equal(1, vm.ActiveUsersCount);
        Assert.Equal(1, vm.DisabledUsersCount);
        Assert.Contains(nameof(AdminPanelViewModel.ActiveUsersCount), changedProps);
        Assert.Contains(nameof(AdminPanelViewModel.DisabledUsersCount), changedProps);

        // Add alice to Team A -> GroupsText updates immediately
        var teamA = vm.Groups.Single(g => g.Id == "g-01");
        vm.SelectedGroup = teamA;
        Assert.Equal("Không có", alice.GroupsText);

        vm.OpenAddMemberDialogCommand.Execute(teamA);
        vm.SelectedMemberToAdd = alice;
        vm.ConfirmAddMemberCommand.Execute(null);
        await Task.Delay(50);

        Assert.Equal("Team A", alice.GroupsText);

        // Remove alice from Team A -> GroupsText reverts to "Không có"
        vm.RemoveMemberCommand.Execute(new UiAdminOption("u-02", "alice (u-02)"));
        await Task.Delay(50);

        Assert.Equal("Không có", alice.GroupsText);
    }

    [Fact]
    public async Task AdminPanelViewModel_LoadDataAsync_MergesSystemAndFolderGrants_AndUpdatesStats()
    {
        var stub = new AdminStubClient(_client)
        {
            SystemGrants =
            [
                new("gr-sys", BuiltInRoles.AuditorId, SubjectType.User, "u-02", null, null)
            ],
            FolderGrantsByPath = new Dictionary<string, IReadOnlyList<GrantInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["/projects"] =
                [
                    new("gr-folder", BuiltInRoles.EditorId, SubjectType.Group, "g-01", "/projects", "item-1")
                ]
            },
            RootFolders =
            [
                new("item-1", "/projects", "projects", ItemKind.Folder, 0, "u-01", 0, DateTime.UtcNow)
            ]
        };

        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        Assert.Equal(2, vm.Grants.Count);
        Assert.Equal(2, vm.TotalGrantsCount);
        Assert.Equal(1, vm.SystemGrantsCount);
        Assert.Equal(1, vm.FolderGrantsCount);
        Assert.Equal(2, vm.GrantSubjectsCount);
        Assert.Contains(vm.Grants, g => g.Id == "gr-sys" && g.IsSystemScope);
        Assert.Contains(vm.Grants, g => g.Id == "gr-folder" && g.TargetDisplay == "/projects");
    }

    [Fact]
    public async Task AdminPanelViewModel_CreateGrant_BlocksDuplicateAndShowsError()
    {
        var stub = new AdminStubClient(_client)
        {
            SystemGrants =
            [
                new("gr-sys", BuiltInRoles.AuditorId, SubjectType.Group, "g-01", null, null)
            ]
        };

        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        vm.OpenCreateGrantDialogCommand.Execute(null);
        await Task.Delay(50);
        vm.GrantSubjectType = "Group";
        vm.SelectedGrantSubject = vm.GrantSubjectOptions.Single(o => o.Id == "g-01");
        vm.SelectedGrantRole = vm.GrantRoleOptions.Single(r => r.Id == BuiltInRoles.AuditorId);

        vm.ConfirmCreateGrantCommand.Execute(null);
        await Task.Delay(50);

        Assert.Null(stub.LastCreateGrant);
        Assert.True(vm.StatusIsError);
        Assert.Single(vm.Grants);
    }

    [Fact]
    public async Task AdminPanelViewModel_SelectedGroupGrantsAndDeleteConfirmation_WorkAsExpected()
    {
        var stub = new AdminStubClient(_client)
        {
            FolderGrantsByPath = new Dictionary<string, IReadOnlyList<GrantInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["/groups/team-a"] =
                [
                    new("gr-team", BuiltInRoles.EditorId, SubjectType.Group, "g-01", "/groups/team-a", "item-2")
                ]
            },
            RootFolders =
            [
                new("item-2", "/groups/team-a", "team-a", ItemKind.Folder, 0, "u-01", 0, DateTime.UtcNow)
            ]
        };

        var vm = new AdminPanelViewModel(stub);
        await vm.LoadDataAsync();

        Assert.True(vm.HasSelectedGroupGrants);
        var groupGrant = Assert.Single(vm.SelectedGroupGrants);
        Assert.Equal("/groups/team-a", groupGrant.TargetDisplay);

        vm.GoToGrantsFromGroupCommand.Execute(null);
        Assert.True(vm.IsGrantsTabSelected);
        Assert.Equal("group", vm.GrantFilter);
        Assert.Equal("Team A", vm.SearchGrantQuery);

        var teamA = Assert.Single(vm.Groups);
        vm.DeleteGroupCommand.Execute(teamA);
        Assert.True(vm.IsDeleteGroupConfirmOpen);
        Assert.Same(teamA, vm.PendingDeleteGroup);
        Assert.Contains("Team A", vm.DeleteGroupConfirmMessage);

        vm.ConfirmDeleteGroupCommand.Execute(null);
        await Task.Delay(50);

        Assert.False(vm.IsDeleteGroupConfirmOpen);
        Assert.Empty(vm.Groups);
        Assert.Empty(vm.Grants);
    }

    private sealed class AdminStubClient(IDfsClient inner) : IDfsClient
    {
        public bool ThrowOnListUsers { get; set; }
        public bool ThrowOnListGroups { get; set; }
        public bool ReturnEmptyGroups { get; set; }
        public IReadOnlyList<GrantInfo> SystemGrants { get; set; } = [];
        public Dictionary<string, IReadOnlyList<GrantInfo>> FolderGrantsByPath { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<ItemInfo>? RootFolders { get; set; }
        public string? LastDeletedGroupId { get; private set; }
        public (string GroupId, string UserId, bool Member)? LastSetGroupMember { get; private set; }
        public (string RoleId, SubjectType SubjectType, string SubjectId, string? Path)? LastCreateGrant { get; private set; }

        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken ct = default)
        {
            if (ThrowOnListUsers) throw new DfsException(ErrorCode.Unavailable, "Server unreachable");
            return Task.FromResult<IReadOnlyList<UserInfo>>(
            [
                new("u-01", "admin", false, new ValueList<string>(["g-01"])),
                new("u-02", "alice", false, new ValueList<string>())
            ]);
        }

        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken ct = default)
            => Task.FromResult(new UserInfo("u-created", username, false, new ValueList<string>()));

        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken ct = default)
        {
            if (ThrowOnListGroups) throw new DfsException(ErrorCode.Unavailable, "Groups unavailable");
            if (ReturnEmptyGroups) return Task.FromResult<IReadOnlyList<GroupInfo>>([]);
            return Task.FromResult<IReadOnlyList<GroupInfo>>(
            [
                new("g-01", "Team A", new ValueList<string>(["u-01"]))
            ]);
        }

        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken ct = default)
        {
            LastSetGroupMember = (groupId, userId, member);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RoleInfo>>(
            [
                new(BuiltInRoles.AuditorId, BuiltInRoles.Auditor, RoleScope.System, true, new ValueList<string>([Permission.AuditView, Permission.ClusterView])),
                new(BuiltInRoles.EditorId, BuiltInRoles.Editor, RoleScope.Item, true, new ValueList<string>([Permission.ItemList, Permission.FileRead, Permission.FileWrite]))
            ]);

        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken ct = default)
        {
            if (path is null) return Task.FromResult(SystemGrants);
            return Task.FromResult(FolderGrantsByPath.TryGetValue(path, out var list) ? list : (IReadOnlyList<GrantInfo>)[]);
        }

        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken ct = default)
        {
            LastCreateGrant = (roleId, subjectType, subjectId, path);
            return Task.FromResult(new GrantInfo("gr-01", roleId, subjectType, subjectId, path, null));
        }

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default) => inner.LoginAsync(username, password, ct);
        public Task LogoutAsync(CancellationToken ct = default) => inner.LogoutAsync(ct);
        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken ct = default)
        {
            if (RootFolders != null)
            {
                return Task.FromResult(path == "/" ? RootFolders : (IReadOnlyList<ItemInfo>)[]);
            }
            return inner.ListDirAsync(path, ct);
        }
        public Task<ItemInfo> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken ct = default) => inner.ListVersionsAsync(path, ct);
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken ct = default) => inner.CreateFolderAsync(path, ct);
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken ct = default) => inner.RenameAsync(path, newName, ct);
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken ct = default) => inner.MoveAsync(path, newParentPath, ct);
        public Task DeleteItemAsync(string path, CancellationToken ct = default) => inner.DeleteItemAsync(path, ct);
        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken ct = default) => inner.UploadFileAsync(path, content, baseVersion, ct);
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken ct = default) => inner.DownloadFileAsync(path, destination, version, ct);
        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken ct = default) => inner.SetUserDisabledAsync(userId, disabled, ct);
        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken ct = default) => inner.ResetPasswordAsync(userId, newPassword, ct);
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken ct = default) => inner.CreateGroupAsync(name, ct);
        public Task DeleteGroupAsync(string groupId, CancellationToken ct = default)
        {
            LastDeletedGroupId = groupId;
            return Task.CompletedTask;
        }
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken ct = default) => inner.CreateRoleAsync(name, scope, permissions, ct);
        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken ct = default) => inner.UpdateRoleAsync(roleId, permissions, ct);
        public Task RevokeGrantAsync(string grantId, CancellationToken ct = default) => inner.RevokeGrantAsync(grantId, ct);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken ct = default) => inner.ListAuditAsync(from, to, userId, limit, ct);
        public Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken ct = default) => inner.ClusterStatusAsync(ct);
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken ct = default) => inner.ClusterStatusDetailsAsync(ct);
        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken ct = default) => inner.GetReplicationStatusAsync(fileId, version, ct);
    }
}
