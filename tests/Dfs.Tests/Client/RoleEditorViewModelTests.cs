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

public sealed class RoleEditorViewModelTests
{
    private readonly FakeDfsClient _fakeClient = new();

    [Fact]
    public async Task LoadRolesAsync_WithFallback_LoadsBuiltInAndCustomRoles()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var vm = new RoleEditorViewModel(_fakeClient);

        await vm.LoadRolesAsync();

        Assert.NotEmpty(vm.Roles);
        Assert.NotNull(vm.SelectedRole);
        Assert.True(vm.SelectedRole.BuiltIn);
        Assert.False(vm.CanEditSelectedRole);
        Assert.All(vm.VisiblePermissions, p => Assert.False(p.IsEnabled));
    }

    [Fact]
    public async Task SelectedRole_FiltersVisiblePermissionsByRoleScope()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        var systemRole = vm.Roles.First(r => r.Scope == RoleScope.System && !r.BuiltIn);
        vm.SelectedRole = systemRole;
        Assert.Equal(7, vm.VisiblePermissions.Count);
        Assert.All(vm.VisiblePermissions, p => Assert.Equal(RoleScope.System, p.Scope));
        Assert.True(vm.CanEditSelectedRole);

        var itemRole = vm.Roles.First(r => r.Scope == RoleScope.Item && !r.BuiltIn);
        vm.SelectedRole = itemRole;
        Assert.Equal(8, vm.VisiblePermissions.Count);
        Assert.All(vm.VisiblePermissions, p => Assert.Equal(RoleScope.Item, p.Scope));
    }

    [Fact]
    public async Task SaveRolePermissionsAsync_TracksDirtyStateAndCallsUpdateRole()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        var customItemRole = vm.Roles.First(r => r.Name == "ProjectReviewer");
        vm.SelectedRole = customItemRole;

        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.CanSaveChanges);

        var fileWritePerm = vm.VisiblePermissions.Single(p => p.Key == Permission.FileWrite);
        fileWritePerm.IsChecked = true;

        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.CanSaveChanges);

        await vm.SaveRolePermissionsAsync();

        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.StatusIsError);
        Assert.True(stub.UpdateCalled);
        Assert.Contains(Permission.FileWrite, vm.SelectedRole!.Permissions);
    }

    [Fact]
    public async Task ConfirmCreateRoleAsync_ValidatesAndCreatesCustomRole()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        vm.OpenCreateRoleDialogCommand.Execute(null);
        Assert.True(vm.IsCreateRoleDialogOpen);
        Assert.True(vm.IsNewRoleItemScope);
        Assert.Equal(8, vm.NewRolePermissions.Count);

        // Empty name validation
        vm.NewRoleName = "   ";
        await vm.ConfirmCreateRoleAsync();
        Assert.True(vm.HasCreateRoleError);
        Assert.True(vm.IsCreateRoleDialogOpen);

        // Switch to System scope
        vm.IsNewRoleSystemScope = true;
        Assert.Equal(7, vm.NewRolePermissions.Count);
        vm.NewRolePermissions.Single(p => p.Key == Permission.AuditView).IsChecked = true;
        vm.NewRoleName = "SecurityAuditor";

        await vm.ConfirmCreateRoleAsync();

        Assert.False(vm.IsCreateRoleDialogOpen);
        Assert.False(vm.HasCreateRoleError);
        Assert.Equal("SecurityAuditor", vm.SelectedRole?.Name);
        Assert.Equal(RoleScope.System, vm.SelectedRole?.Scope);
        Assert.Contains(Permission.AuditView, vm.SelectedRole!.Permissions);
    }

    [Fact]
    public async Task AdminShellViewModel_NavigateRolesCommand_SelectsRolesTab()
    {
        await _fakeClient.LoginAsync("demo", "demo");
        var shell = new AdminShellViewModel(_fakeClient, new UserRef("u-demo", "demo"), () => { });

        shell.NavigateRolesCommand.Execute(null);

        Assert.Same(shell.AdminPanelVm, shell.CurrentPage);
        Assert.Equal(3, shell.AdminPanelVm.SelectedTabIndex);
        Assert.True(shell.AdminPanelVm.IsRolesTabSelected);
    }

    [Fact]
    public async Task SelectedRoleScopeHint_DoesNotExposeInternalDocPaths()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        foreach (var role in vm.Roles)
        {
            vm.SelectedRole = role;
            Assert.DoesNotContain("docs/", vm.SelectedRoleScopeHint, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("rbac.md", vm.SelectedRoleScopeHint, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task EmptyStates_DistinguishSearchMissNoRolesAndApiError()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        // 1. Search miss
        vm.SearchQuery = "nonexistent-role-xyz";
        Assert.False(vm.HasVisibleRoles);
        Assert.True(vm.IsSearchEmptyState);
        Assert.False(vm.IsNoRolesEmptyState);
        Assert.False(vm.IsLoadErrorEmptyState);

        vm.ClearSearchCommand.Execute(null);
        Assert.True(vm.HasVisibleRoles);
        Assert.False(vm.IsSearchEmptyState);

        // 2. Empty role list
        stub.ReturnEmptyOnList = true;
        await vm.LoadRolesAsync();
        Assert.True(vm.IsNoRolesEmptyState);
        Assert.False(vm.IsLoadErrorEmptyState);

        // 3. API error
        stub.ThrowOnList = true;
        await vm.LoadRolesAsync();
        Assert.True(vm.IsLoadErrorEmptyState);
        Assert.False(vm.IsNoRolesEmptyState);
    }

    [Fact]
    public async Task SwitchingRoleWithUnsavedChanges_PromptsAndSupportsDiscard()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        var customRole = vm.Roles.First(r => r.Name == "ProjectReviewer");
        var otherRole = vm.Roles.First(r => r.Name == "CustomSys");
        vm.SelectedRole = customRole;

        vm.VisiblePermissions.Single(p => p.Key == Permission.FileWrite).IsChecked = true;
        Assert.True(vm.HasUnsavedChanges);

        // Attempt to switch role -> blocked by prompt
        vm.SelectedRole = otherRole;
        Assert.True(vm.IsUnsavedChangesPromptVisible);
        Assert.Equal(customRole, vm.SelectedRole);

        // Discard and continue -> switches to otherRole
        vm.DiscardAndContinueCommand.Execute(null);
        await Task.Delay(30);
        Assert.False(vm.IsUnsavedChangesPromptVisible);
        Assert.Equal(otherRole, vm.SelectedRole);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task AdminPanelViewModel_SyncsRolesAndBindsSelectedGrantRoleId()
    {
        var stub = new RoleStubClient(_fakeClient);
        var adminVm = new AdminPanelViewModel(stub);

        await adminVm.LoadDataAsync();

        Assert.Equal(3, adminVm.RoleEditorVm.Roles.Count);

        adminVm.RoleEditorVm.OpenCreateRoleDialogCommand.Execute(null);
        adminVm.RoleEditorVm.NewRoleName = "CustomGrantRole";
        await adminVm.RoleEditorVm.ConfirmCreateRoleAsync();

        var createdRole = adminVm.RoleEditorVm.Roles.Single(r => r.Name == "CustomGrantRole");
        adminVm.SelectedGrantRole = createdRole;
        Assert.Equal(createdRole.Id, adminVm.GrantRoleId);
    }

    [Fact]
    public async Task RoleEditorViewModel_WithoutRoleManagePermission_IsReadOnly()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub, canManageRoles: false);
        await vm.LoadRolesAsync();

        var customRole = vm.Roles.First(r => r.Name == "ProjectReviewer");
        vm.SelectedRole = customRole;

        Assert.False(vm.CanManageRoles);
        Assert.True(vm.IsReadOnlyRoleMode);
        Assert.False(vm.CanCreateRole);
        Assert.False(vm.CanEditSelectedRole);
        Assert.All(vm.VisiblePermissions, p => Assert.False(p.IsEnabled));
    }

    [Fact]
    public async Task AdminPanelViewModel_LoadDataAsync_PreservesUnsavedRoleChanges()
    {
        var stub = new RoleStubClient(_fakeClient);
        var adminVm = new AdminPanelViewModel(stub);
        await adminVm.LoadDataAsync();

        var customRole = adminVm.RoleEditorVm.Roles.First(r => r.Name == "ProjectReviewer");
        adminVm.RoleEditorVm.SelectedRole = customRole;

        var toggledPerm = adminVm.RoleEditorVm.VisiblePermissions.First(p => !p.IsChecked);
        toggledPerm.IsChecked = true;
        Assert.True(adminVm.RoleEditorVm.HasUnsavedChanges);

        // Simulate switching to Users/Groups/Grants or global sync calling LoadDataAsync
        await adminVm.LoadDataAsync();

        Assert.True(adminVm.RoleEditorVm.HasUnsavedChanges);
        Assert.Equal(customRole.Id, adminVm.RoleEditorVm.SelectedRole?.Id);
        Assert.True(adminVm.RoleEditorVm.VisiblePermissions.First(p => p.Key == toggledPerm.Key).IsChecked);
    }

    [Fact]
    public async Task AdminShellViewModel_NavigateTabs_PreservesUnsavedRoleChanges()
    {
        var stub = new RoleStubClient(_fakeClient);
        var shell = new AdminShellViewModel(stub, new UserRef("u-1", "admin"), () => { });
        await shell.AdminPanelVm.LoadDataAsync();

        var customRole = shell.AdminPanelVm.RoleEditorVm.Roles.First(r => r.Name == "ProjectReviewer");
        shell.AdminPanelVm.RoleEditorVm.SelectedRole = customRole;

        var toggledPerm = shell.AdminPanelVm.RoleEditorVm.VisiblePermissions.First(p => !p.IsChecked);
        toggledPerm.IsChecked = true;
        Assert.True(shell.AdminPanelVm.RoleEditorVm.HasUnsavedChanges);

        shell.NavigateGrantsCommand.Execute(null);
        await Task.Delay(50);
        shell.NavigateRolesCommand.Execute(null);
        await Task.Delay(50);

        Assert.True(shell.AdminPanelVm.RoleEditorVm.HasUnsavedChanges);
        Assert.Equal(customRole.Id, shell.AdminPanelVm.RoleEditorVm.SelectedRole?.Id);
        Assert.True(shell.AdminPanelVm.RoleEditorVm.VisiblePermissions.First(p => p.Key == toggledPerm.Key).IsChecked);
    }

    [Fact]
    public async Task OpenCreateRoleDialog_WhenHasUnsavedChanges_PromptsBeforeOpening()
    {
        var stub = new RoleStubClient(_fakeClient);
        var vm = new RoleEditorViewModel(stub);
        await vm.LoadRolesAsync();

        var customRole = vm.Roles.First(r => r.Name == "ProjectReviewer");
        vm.SelectedRole = customRole;

        var toggledPerm = vm.VisiblePermissions.First(p => !p.IsChecked);
        toggledPerm.IsChecked = true;
        Assert.True(vm.HasUnsavedChanges);

        vm.OpenCreateRoleDialogCommand.Execute(null);
        Assert.True(vm.IsUnsavedChangesPromptVisible);
        Assert.False(vm.IsCreateRoleDialogOpen);

        vm.CancelPendingNavigationCommand.Execute(null);
        Assert.False(vm.IsUnsavedChangesPromptVisible);
        Assert.False(vm.IsCreateRoleDialogOpen);
        Assert.True(vm.HasUnsavedChanges);

        vm.OpenCreateRoleDialogCommand.Execute(null);
        Assert.True(vm.IsUnsavedChangesPromptVisible);
        vm.DiscardAndContinueCommand.Execute(null);
        await Task.Delay(50);

        Assert.False(vm.IsUnsavedChangesPromptVisible);
        Assert.False(vm.HasUnsavedChanges);
        Assert.True(vm.IsCreateRoleDialogOpen);
    }

    private sealed class RoleStubClient(IDfsClient inner) : IDfsClient
    {
        private readonly List<RoleInfo> _roles =
        [
            new(BuiltInRoles.AdminId, BuiltInRoles.Admin, RoleScope.System, true,
                new ValueList<string>([Permission.UserManage, Permission.GroupManage, Permission.RoleManage, Permission.ClusterView, Permission.ClusterManage, Permission.AuditView])),
            new("r-sys-custom", "CustomSys", RoleScope.System, false,
                new ValueList<string>([Permission.ClusterView])),
            new("r-item-custom", "ProjectReviewer", RoleScope.Item, false,
                new ValueList<string>([Permission.ItemList, Permission.FileRead]))
        ];

        public bool UpdateCalled { get; private set; }
        public bool ReturnEmptyOnList { get; set; }
        public bool ThrowOnList { get; set; }

        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default)
        {
            if (ThrowOnList)
                throw new DfsException(ErrorCode.Unavailable, "Metadata unavailable");
            if (ReturnEmptyOnList)
                return Task.FromResult<IReadOnlyList<RoleInfo>>([]);
            return Task.FromResult<IReadOnlyList<RoleInfo>>(_roles.ToList());
        }

        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken ct = default)
        {
            var created = new RoleInfo($"r-{_roles.Count + 1}", name, scope, false, new ValueList<string>(permissions));
            _roles.Add(created);
            return Task.FromResult(created);
        }

        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken ct = default)
        {
            UpdateCalled = true;
            var idx = _roles.FindIndex(r => r.Id == roleId);
            var updated = _roles[idx] with { Permissions = new ValueList<string>(permissions) };
            _roles[idx] = updated;
            return Task.FromResult(updated);
        }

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
}
