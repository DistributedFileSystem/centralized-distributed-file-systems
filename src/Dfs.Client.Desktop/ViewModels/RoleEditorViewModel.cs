using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class RoleEditorViewModel : ViewModelBase
{
    private static readonly (string Key, string Description, RoleScope Scope)[] AllPermissionCatalog =
    [
        // System Scope Permissions (6)
        (Permission.UserManage, "Tạo, khóa, mở khóa và đặt lại mật khẩu người dùng", RoleScope.System),
        (Permission.GroupManage, "Tạo nhóm và thêm/xóa thành viên trong nhóm", RoleScope.System),
        (Permission.RoleManage, "Tạo và chỉnh sửa vai trò tùy chỉnh", RoleScope.System),
        (Permission.ClusterView, "Xem trạng thái cụm Metadata & Data Servers", RoleScope.System),
        (Permission.ClusterManage, "Thao tác quản trị cụm lưu trữ", RoleScope.System),
        (Permission.AuditView, "Xem nhật ký kiểm toán hệ thống", RoleScope.System),
        (Permission.OrgManage, "Tạo, xóa và quản trị toàn bộ tổ chức", RoleScope.System),
        (Permission.OrgMemberManage, "Thêm/xóa thành viên trong tổ chức", RoleScope.Organization),
        (Permission.OrgWorkspaceManage, "Quản lý thư mục & workspace thuộc tổ chức", RoleScope.Organization),
        (Permission.OrgAuditView, "Xem nhật ký kiểm toán của tổ chức", RoleScope.Organization),

        // Item Scope Permissions (8)
        (Permission.ItemList, "Liệt kê thư mục và xem metadata tệp tin", RoleScope.Item),
        (Permission.FileRead, "Đọc và tải xuống tệp tin", RoleScope.Item),
        (Permission.FileWrite, "Tải lên và ghi đè phiên bản tệp mới", RoleScope.Item),
        (Permission.ItemCreate, "Tạo thư mục mới trong cây thư mục", RoleScope.Item),
        (Permission.ItemRename, "Đổi tên hoặc di chuyển tệp và thư mục", RoleScope.Item),
        (Permission.ItemDelete, "Xóa tệp tin và cây thư mục", RoleScope.Item),
        (Permission.ItemShare, "Cấp hoặc thu hồi quyền truy cập trên mục", RoleScope.Item),
        (Permission.VersionManage, "Quản lý phiên bản lịch sử tệp", RoleScope.Item),
    ];

    private readonly IDfsClient _client;
    private bool _canManageRoles;
    private readonly bool _canManageSystemRoles;
    private string _searchQuery = "";
    private UiRoleItem? _selectedRole;
    private bool _isBusy;
    private bool _isRoleDetailModalOpen;
    private bool _hasUnsavedChanges;
    private bool _loadFailed;
    private string _statusMessage = "";
    private bool _statusIsError;

    // Unsaved changes guard state
    private bool _isUnsavedChangesPromptVisible;
    private UiRoleItem? _pendingRoleAfterDiscard;
    private bool _pendingRefreshAfterDiscard;
    private bool _pendingCreateDialogAfterDiscard;
    private bool _bypassUnsavedGuard;

    // Create Role Dialog state
    private bool _isCreateRoleDialogOpen;
    private string _newRoleName = "";
    private RoleScope _newRoleScope = RoleScope.Item;
    private string _createRoleError = "";

    public ObservableCollection<UiRoleItem> Roles { get; } = [];
    public ObservableCollection<UiPermissionItem> VisiblePermissions { get; } = [];
    public ObservableCollection<UiPermissionItem> NewRolePermissions { get; } = [];

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                OnPropertyChanged(nameof(FilteredRoles));
                NotifyEmptyStates();
            }
        }
    }

    public IEnumerable<UiRoleItem> FilteredRoles => string.IsNullOrWhiteSpace(_searchQuery)
        ? Roles
        : Roles.Where(r => r.Name.Contains(_searchQuery.Trim(), StringComparison.OrdinalIgnoreCase));

    public UiRoleItem? SelectedRole
    {
        get => _selectedRole;
        set
        {
            if (EqualityComparer<UiRoleItem?>.Default.Equals(_selectedRole, value))
                return;

            if (!_bypassUnsavedGuard && _hasUnsavedChanges && _selectedRole != null)
            {
                _pendingRoleAfterDiscard = value;
                _pendingRefreshAfterDiscard = false;
                _pendingCreateDialogAfterDiscard = false;
                IsUnsavedChangesPromptVisible = true;
                // Re-notify current selection so ListBox snaps back visually until user decides
                OnPropertyChanged(nameof(SelectedRole));
                return;
            }

            SetSelectedRoleDirect(value);
        }
    }

    public bool CanManageRoles => _canManageRoles;
    public bool CanManageSystemRoles => _canManageSystemRoles;
    public bool IsReadOnlyRoleMode => !_canManageRoles;
    public bool CanCreateRole => _canManageRoles && !IsBusy;
    public bool IsRoleDetailModalOpen
    {
        get => _isRoleDetailModalOpen;
        set => SetProperty(ref _isRoleDetailModalOpen, value);
    }
    public int CheckedRolesCount => Roles.Count(r => r.IsSelected);
    public bool HasCheckedRoles => Roles.Any(r => r.IsSelected);
    public string CheckedRolesSummary => $"Đã chọn {CheckedRolesCount} vai trò";
    public bool HasSelectedRole => _selectedRole != null;
    public bool CanEditSelectedRole => _canManageRoles && _selectedRole != null && !_selectedRole.BuiltIn && (_canManageSystemRoles || _selectedRole.Scope == RoleScope.Item);
    public void EnableItemRoleManagement(bool enabled)
    {
        var effective = _canManageSystemRoles || enabled;
        if (_canManageRoles == effective) return;
        _canManageRoles = effective;
        OnPropertyChanged(nameof(CanManageRoles));
        OnPropertyChanged(nameof(IsReadOnlyRoleMode));
        OnPropertyChanged(nameof(CanCreateRole));
        OnPropertyChanged(nameof(CanEditSelectedRole));
        RebuildVisiblePermissions();
    }
    public string SelectedRoleTitle => _selectedRole?.Name ?? "Chưa chọn vai trò";
    public string SelectedRoleMeta => _selectedRole == null
        ? ""
        : $"Mã vai trò: {_selectedRole.Id} | Phạm vi: {_selectedRole.ScopeLabel} | Loại: {_selectedRole.KindLabel}";
    public string SelectedRoleScopeHint => _selectedRole == null
        ? "Chọn một vai trò bên trái để xem hoặc chỉnh sửa quyền."
        : _selectedRole.Scope == RoleScope.System
            ? "Vai trò mặc định chỉ xem · Nhấn Nhân bản tùy chỉnh hoặc Tạo vai trò mới để tự do chọn bộ quyền Hệ thống."
            : "Vai trò mặc định chỉ xem · Nhấn Nhân bản tùy chỉnh hoặc Tạo vai trò mới để tự do chọn bộ quyền Tài nguyên.";

    public bool HasVisibleRoles => FilteredRoles.Any();
    public bool IsLoadErrorEmptyState => _loadFailed && Roles.Count == 0 && !IsBusy;
    public bool IsNoRolesEmptyState => !_loadFailed && Roles.Count == 0 && !IsBusy;
    public bool IsSearchEmptyState => !_loadFailed && Roles.Count > 0 && !FilteredRoles.Any() && !IsBusy;

    public bool IsUnsavedChangesPromptVisible
    {
        get => _isUnsavedChangesPromptVisible;
        private set => SetProperty(ref _isUnsavedChangesPromptVisible, value);
    }

    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set
        {
            if (SetProperty(ref _hasUnsavedChanges, value))
            {
                OnPropertyChanged(nameof(CanSaveChanges));
            }
        }
    }

    public bool CanSaveChanges => CanEditSelectedRole && HasUnsavedChanges && !IsBusy;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanSaveChanges));
                OnPropertyChanged(nameof(CanCreateRole));
                NotifyEmptyStates();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        set
        {
            if (SetProperty(ref _statusIsError, value))
            {
                OnPropertyChanged(nameof(StatusBackground));
                OnPropertyChanged(nameof(StatusBorderBrush));
                OnPropertyChanged(nameof(StatusForeground));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_statusMessage);
    public string StatusBackground => _statusIsError ? "#FEF2F2" : "#ECFDF5";
    public string StatusBorderBrush => _statusIsError ? "#FCA5A5" : "#A7F3D0";
    public string StatusForeground => _statusIsError ? "#991B1B" : "#065F46";

    // Create Role Modal Properties
    public bool IsCreateRoleDialogOpen
    {
        get => _isCreateRoleDialogOpen;
        set => SetProperty(ref _isCreateRoleDialogOpen, value);
    }

    public string NewRoleName
    {
        get => _newRoleName;
        set => SetProperty(ref _newRoleName, value);
    }

    public bool IsNewRoleSystemScope
    {
        get => _newRoleScope == RoleScope.System;
        set
        {
            if (value && _newRoleScope != RoleScope.System)
            {
                _newRoleScope = RoleScope.System;
                OnPropertyChanged(nameof(IsNewRoleSystemScope));
                OnPropertyChanged(nameof(IsNewRoleItemScope));
                OnPropertyChanged(nameof(IsOrganizationScope));
                RebuildNewRolePermissions();
            }
        }
    }

    public bool IsNewRoleItemScope
    {
        get => _newRoleScope == RoleScope.Item;
        set
        {
            if (value && _newRoleScope != RoleScope.Item)
            {
                _newRoleScope = RoleScope.Item;
                OnPropertyChanged(nameof(IsNewRoleSystemScope));
                OnPropertyChanged(nameof(IsNewRoleItemScope));
                OnPropertyChanged(nameof(IsOrganizationScope));
                RebuildNewRolePermissions();
            }
        }
    }

    public bool IsOrganizationScope
    {
        get => _newRoleScope == RoleScope.Organization;
        set
        {
            if (value && _newRoleScope != RoleScope.Organization)
            {
                _newRoleScope = RoleScope.Organization;
                OnPropertyChanged(nameof(IsOrganizationScope));
                OnPropertyChanged(nameof(IsNewRoleSystemScope));
                OnPropertyChanged(nameof(IsNewRoleItemScope));
                RebuildNewRolePermissions();
            }
        }
    }

    public string CreateRoleError
    {
        get => _createRoleError;
        private set
        {
            if (SetProperty(ref _createRoleError, value))
            {
                OnPropertyChanged(nameof(HasCreateRoleError));
            }
        }
    }

    public bool HasCreateRoleError => !string.IsNullOrEmpty(_createRoleError);

    public ICommand RefreshCommand { get; }
    public ICommand SaveRolePermissionsCommand { get; }
    public ICommand ResetSelectionCommand { get; }
    public ICommand OpenCreateRoleDialogCommand { get; }
    public ICommand CloneSelectedRoleCommand { get; }
    public ICommand InspectRoleCommand { get; }
    public ICommand CloseRoleDetailModalCommand { get; }
    public ICommand ClearRoleSelectionCommand { get; }
    public ICommand ConfirmCreateRoleCommand { get; }
    public ICommand CancelCreateRoleDialogCommand { get; }
    public ICommand DismissStatusCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand SaveAndContinueCommand { get; }
    public ICommand DiscardAndContinueCommand { get; }
    public ICommand CancelPendingNavigationCommand { get; }

    public RoleEditorViewModel(IDfsClient client, bool canManageRoles = true)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _canManageRoles = canManageRoles;
        _canManageSystemRoles = canManageRoles;

        RefreshCommand = new AsyncRelayCommand(async () =>
        {
            if (_hasUnsavedChanges)
            {
                _pendingRefreshAfterDiscard = true;
                _pendingCreateDialogAfterDiscard = false;
                _pendingRoleAfterDiscard = null;
                IsUnsavedChangesPromptVisible = true;
                return;
            }
            await LoadRolesAsync();
        });
        SaveRolePermissionsCommand = new AsyncRelayCommand(async () => await SaveRolePermissionsAsync());
        ResetSelectionCommand = new RelayCommand(() =>
        {
            RebuildVisiblePermissions();
            HasUnsavedChanges = false;
        });

        OpenCreateRoleDialogCommand = new RelayCommand(() =>
        {
            if (!_canManageRoles) return;
            if (_hasUnsavedChanges)
            {
                _pendingCreateDialogAfterDiscard = true;
                _pendingRefreshAfterDiscard = false;
                _pendingRoleAfterDiscard = null;
                IsUnsavedChangesPromptVisible = true;
                return;
            }

            OpenCreateRoleDialogInternal();
        });

        InspectRoleCommand = new RelayCommand(param =>
        {
            var target = param as UiRoleItem ?? Roles.FirstOrDefault(r => r.IsSelected) ?? SelectedRole;
            if (target is null) return;
            SelectedRole = target;
            IsRoleDetailModalOpen = true;
        });
        CloseRoleDetailModalCommand = new RelayCommand(() => IsRoleDetailModalOpen = false);
        ClearRoleSelectionCommand = new RelayCommand(() =>
        {
            foreach (var r in Roles) r.IsSelected = false;
            NotifyCheckedRolesChanged();
        });
        CloneSelectedRoleCommand = new RelayCommand(param =>
        {
            var target = param as UiRoleItem ?? Roles.FirstOrDefault(r => r.IsSelected) ?? _selectedRole;
            if (!_canManageRoles || target is null || IsBusy) return;
            SelectedRole = target;
            IsRoleDetailModalOpen = false;
            OpenCreateRoleDialogInternal();
            NewRoleName = $"{target.Name} Custom";
            _newRoleScope = _canManageSystemRoles ? target.Scope : RoleScope.Item;
            OnPropertyChanged(nameof(IsNewRoleSystemScope));
            OnPropertyChanged(nameof(IsNewRoleItemScope));
            OnPropertyChanged(nameof(IsOrganizationScope));
            RebuildNewRolePermissions();
            foreach (var perm in NewRolePermissions)
            {
                perm.IsChecked = target.Permissions.Contains(perm.Key, StringComparer.Ordinal);
            }
        });
        ConfirmCreateRoleCommand = new AsyncRelayCommand(async () => await ConfirmCreateRoleAsync());
        CancelCreateRoleDialogCommand = new RelayCommand(() =>
        {
            CreateRoleError = "";
            IsCreateRoleDialogOpen = false;
        });
        DismissStatusCommand = new RelayCommand(() => StatusMessage = "");
        ClearSearchCommand = new RelayCommand(() => SearchQuery = "");
        SaveAndContinueCommand = new AsyncRelayCommand(async () => await ExecuteSaveAndContinueAsync());
        DiscardAndContinueCommand = new AsyncRelayCommand(async () => await ExecuteDiscardAndContinueAsync());
        CancelPendingNavigationCommand = new RelayCommand(() =>
        {
            _pendingRoleAfterDiscard = null;
            _pendingRefreshAfterDiscard = false;
            _pendingCreateDialogAfterDiscard = false;
            IsUnsavedChangesPromptVisible = false;
        });
    }

    public async Task LoadRolesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        _loadFailed = false;
        StatusMessage = "";
        StatusIsError = false;

        var previousSelectedId = SelectedRole?.Id;

        try
        {
            var rawRoles = await _client.ListRolesAsync();
            Roles.Clear();
            foreach (var role in rawRoles)
            {
                var uiRole = new UiRoleItem(role) { SelectionChanged = NotifyCheckedRolesChanged };
                Roles.Add(uiRole);
            }

            OnPropertyChanged(nameof(FilteredRoles));
            SelectRoleAfterLoad(previousSelectedId);
        }
        catch (NotSupportedException) when (IsDemoFakeClient(_client))
        {
            LoadFallbackRoles(previousSelectedId);
        }
        catch (DfsException ex)
        {
            _loadFailed = true;
            SetStatus($"Không thể tải danh sách vai trò: {ex.Message} ({ex.Code})", isError: true);
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            SetStatus($"Lỗi tải danh sách vai trò: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
            NotifyEmptyStates();
        }
    }

    public async Task SaveRolePermissionsAsync()
    {
        if (!_canManageRoles || SelectedRole == null || SelectedRole.BuiltIn || IsBusy)
        {
            return;
        }

        IsBusy = true;
        var roleId = SelectedRole.Id;
        var selectedPermissions = VisiblePermissions
            .Where(p => p.IsChecked)
            .Select(p => p.Key)
            .ToArray();

        try
        {
            RoleInfo updated;
            try
            {
                updated = await _client.UpdateRoleAsync(roleId, selectedPermissions);
            }
            catch (NotSupportedException) when (IsDemoFakeClient(_client))
            {
                // Offline demo fallback for FakeDfsClient
                updated = SelectedRole.Raw with { Permissions = new ValueList<string>(selectedPermissions) };
            }

            ReplaceRoleInList(updated);
            HasUnsavedChanges = false;
            SetStatus($"Đã cập nhật quyền cho vai trò '{updated.Name}' ({updated.Permissions.Count} quyền).", isError: false);
        }
        catch (DfsException ex)
        {
            SetStatus($"Không thể lưu vai trò: {ex.Message} ({ex.Code})", isError: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi khi cập nhật vai trò: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ConfirmCreateRoleAsync()
    {
        if (!_canManageRoles || IsBusy) return;

        var trimmedName = NewRoleName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            CreateRoleError = "Vui lòng nhập tên vai trò.";
            return;
        }

        if (Roles.Any(r => string.Equals(r.Name, trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            CreateRoleError = $"Vai trò '{trimmedName}' đã tồn tại.";
            return;
        }

        var chosenPermissions = NewRolePermissions
            .Where(p => p.IsChecked)
            .Select(p => p.Key)
            .ToArray();

        IsBusy = true;
        CreateRoleError = "";

        try
        {
            RoleInfo created;
            try
            {
                created = await _client.CreateRoleAsync(trimmedName, _newRoleScope, chosenPermissions);
            }
            catch (NotSupportedException) when (IsDemoFakeClient(_client))
            {
                created = new RoleInfo(
                    $"r-custom-{Guid.NewGuid():N}"[..12],
                    trimmedName,
                    _newRoleScope,
                    BuiltIn: false,
                    new ValueList<string>(chosenPermissions));
            }

            var uiItem = new UiRoleItem(created) { SelectionChanged = NotifyCheckedRolesChanged };
            Roles.Add(uiItem);
            OnPropertyChanged(nameof(FilteredRoles));
            SetSelectedRoleDirect(uiItem);
            IsCreateRoleDialogOpen = false;
            NotifyEmptyStates();
            SetStatus($"Đã tạo vai trò '{created.Name}' ({uiItem.ScopeLabel}) thành công.", isError: false);
        }
        catch (DfsException ex)
        {
            CreateRoleError = $"Lỗi từ máy chủ: {ex.Message} ({ex.Code})";
        }
        catch (Exception ex)
        {
            CreateRoleError = $"Không thể tạo vai trò: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadFallbackRoles(string? previousSelectedId)
    {
        if (Roles.Count == 0)
        {
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.AdminId, BuiltInRoles.Admin, RoleScope.System, true,
                new ValueList<string>([Permission.UserManage, Permission.GroupManage, Permission.RoleManage, Permission.ClusterView, Permission.ClusterManage, Permission.AuditView]))) { SelectionChanged = NotifyCheckedRolesChanged });
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.AuditorId, BuiltInRoles.Auditor, RoleScope.System, true,
                new ValueList<string>([Permission.ClusterView, Permission.AuditView]))) { SelectionChanged = NotifyCheckedRolesChanged });
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.OwnerId, BuiltInRoles.Owner, RoleScope.Item, true,
                new ValueList<string>([Permission.ItemList, Permission.FileRead, Permission.FileWrite, Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete, Permission.ItemShare, Permission.VersionManage]))) { SelectionChanged = NotifyCheckedRolesChanged });
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.EditorId, BuiltInRoles.Editor, RoleScope.Item, true,
                new ValueList<string>([Permission.ItemList, Permission.FileRead, Permission.FileWrite, Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete]))) { SelectionChanged = NotifyCheckedRolesChanged });
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.ViewerId, BuiltInRoles.Viewer, RoleScope.Item, true,
                new ValueList<string>([Permission.ItemList, Permission.FileRead]))) { SelectionChanged = NotifyCheckedRolesChanged });
            Roles.Add(new UiRoleItem(new RoleInfo("r-custom-01", "Custom_Auditor", RoleScope.System, false,
                new ValueList<string>([Permission.ClusterView, Permission.AuditView]))) { SelectionChanged = NotifyCheckedRolesChanged });
            Roles.Add(new UiRoleItem(new RoleInfo("r-custom-02", "Project_Reviewer", RoleScope.Item, false,
                new ValueList<string>([Permission.ItemList, Permission.FileRead]))) { SelectionChanged = NotifyCheckedRolesChanged });
        }

        OnPropertyChanged(nameof(FilteredRoles));
        SelectRoleAfterLoad(previousSelectedId);
    }

    private void SelectRoleAfterLoad(string? preferredId)
    {
        if (!string.IsNullOrEmpty(preferredId))
        {
            var match = Roles.FirstOrDefault(r => r.Id == preferredId);
            if (match != null)
            {
                SetSelectedRoleDirect(match);
                return;
            }
        }

        SetSelectedRoleDirect(Roles.FirstOrDefault());
    }

    private void ReplaceRoleInList(RoleInfo updated)
    {
        var idx = -1;
        for (int i = 0; i < Roles.Count; i++)
        {
            if (Roles[i].Id == updated.Id)
            {
                idx = i;
                break;
            }
        }

        var replacement = new UiRoleItem(updated) { SelectionChanged = NotifyCheckedRolesChanged };
        if (idx >= 0)
        {
            Roles[idx] = replacement;
        }
        else
        {
            Roles.Add(replacement);
        }

        OnPropertyChanged(nameof(FilteredRoles));
        SetSelectedRoleDirect(replacement);
    }

    private void SetSelectedRoleDirect(UiRoleItem? value)
    {
        _bypassUnsavedGuard = true;
        try
        {
            if (SetProperty(ref _selectedRole, value, nameof(SelectedRole)))
            {
                RebuildVisiblePermissions();
                HasUnsavedChanges = false;
                NotifySelectionProperties();
            }
        }
        finally
        {
            _bypassUnsavedGuard = false;
        }
    }

    private async Task ExecuteSaveAndContinueAsync()
    {
        IsUnsavedChangesPromptVisible = false;
        await SaveRolePermissionsAsync();
        if (HasUnsavedChanges) return; // Save failed; keep user on current role

        await ExecutePendingNavigationAsync();
    }

    private async Task ExecuteDiscardAndContinueAsync()
    {
        IsUnsavedChangesPromptVisible = false;
        HasUnsavedChanges = false;
        RebuildVisiblePermissions();
        await ExecutePendingNavigationAsync();
    }

    private async Task ExecutePendingNavigationAsync()
    {
        var targetRole = _pendingRoleAfterDiscard;
        var shouldRefresh = _pendingRefreshAfterDiscard;
        var shouldOpenCreateDialog = _pendingCreateDialogAfterDiscard;
        _pendingRoleAfterDiscard = null;
        _pendingRefreshAfterDiscard = false;
        _pendingCreateDialogAfterDiscard = false;

        if (shouldRefresh)
        {
            await LoadRolesAsync();
        }
        else if (shouldOpenCreateDialog)
        {
            OpenCreateRoleDialogInternal();
        }
        else if (targetRole != null)
        {
            SetSelectedRoleDirect(targetRole);
        }
    }

    private void OpenCreateRoleDialogInternal()
    {
        NewRoleName = "";
        CreateRoleError = "";
        _newRoleScope = RoleScope.Item;
        OnPropertyChanged(nameof(IsNewRoleSystemScope));
        OnPropertyChanged(nameof(IsNewRoleItemScope));
        OnPropertyChanged(nameof(IsOrganizationScope));
        RebuildNewRolePermissions();
        IsCreateRoleDialogOpen = true;
    }

    private void NotifyCheckedRolesChanged()
    {
        OnPropertyChanged(nameof(CheckedRolesCount));
        OnPropertyChanged(nameof(HasCheckedRoles));
        OnPropertyChanged(nameof(CheckedRolesSummary));
    }

    private void NotifyEmptyStates()
    {
        OnPropertyChanged(nameof(HasVisibleRoles));
        OnPropertyChanged(nameof(IsLoadErrorEmptyState));
        OnPropertyChanged(nameof(IsNoRolesEmptyState));
        OnPropertyChanged(nameof(IsSearchEmptyState));
    }

    private void RebuildVisiblePermissions()
    {
        VisiblePermissions.Clear();
        if (_selectedRole == null) return;

        var activeSet = new HashSet<string>(_selectedRole.Permissions, StringComparer.OrdinalIgnoreCase);
        var isEnabled = _canManageRoles && !_selectedRole.BuiltIn && (_canManageSystemRoles || _selectedRole.Scope == RoleScope.Item);

        foreach (var (key, desc, scope) in AllPermissionCatalog)
        {
            if (_selectedRole.Scope == RoleScope.Organization)
            {
                if (scope == RoleScope.System) continue;
            }
            else if (scope != _selectedRole.Scope) continue;

            VisiblePermissions.Add(new UiPermissionItem(
                key,
                desc,
                scope,
                isChecked: activeSet.Contains(key),
                isEnabled: isEnabled,
                onChanged: UpdateDirtyState));
        }
    }

    private void RebuildNewRolePermissions()
    {
        NewRolePermissions.Clear();
        foreach (var (key, desc, scope) in AllPermissionCatalog)
        {
            if (_newRoleScope == RoleScope.Organization)
            {
                if (scope == RoleScope.System) continue;
            }
            else if (scope != _newRoleScope) continue;
            NewRolePermissions.Add(new UiPermissionItem(key, desc, scope, isChecked: false, isEnabled: true));
        }
    }

    private void UpdateDirtyState()
    {
        if (_selectedRole == null || _selectedRole.BuiltIn)
        {
            HasUnsavedChanges = false;
            return;
        }

        var original = new HashSet<string>(_selectedRole.Permissions, StringComparer.OrdinalIgnoreCase);
        var current = VisiblePermissions.Where(p => p.IsChecked).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HasUnsavedChanges = !original.SetEquals(current);
    }

    private void NotifySelectionProperties()
    {
        OnPropertyChanged(nameof(HasSelectedRole));
        OnPropertyChanged(nameof(CanEditSelectedRole));
        OnPropertyChanged(nameof(SelectedRoleTitle));
        OnPropertyChanged(nameof(SelectedRoleMeta));
        OnPropertyChanged(nameof(SelectedRoleScopeHint));
        OnPropertyChanged(nameof(CanSaveChanges));
    }

    private void SetStatus(string message, bool isError)
    {
        StatusIsError = isError;
        StatusMessage = message;
    }

    private static bool IsDemoFakeClient(IDfsClient client) =>
        client.GetType().FullName?.StartsWith("Dfs.Fakes.", StringComparison.Ordinal) == true;
}
