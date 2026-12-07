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
        (Permission.RoleManage, "Tạo và chỉnh sửa vai trò tùy chỉnh (Custom Roles)", RoleScope.System),
        (Permission.ClusterView, "Xem trạng thái cụm Metadata & Data Servers", RoleScope.System),
        (Permission.ClusterManage, "Thao tác quản trị cụm lưu trữ", RoleScope.System),
        (Permission.AuditView, "Xem nhật ký kiểm toán hệ thống (Audit Log)", RoleScope.System),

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
    private string _searchQuery = "";
    private UiRoleItem? _selectedRole;
    private bool _isBusy;
    private bool _hasUnsavedChanges;
    private string _statusMessage = "";
    private bool _statusIsError;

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
            if (SetProperty(ref _selectedRole, value))
            {
                RebuildVisiblePermissions();
                HasUnsavedChanges = false;
                NotifySelectionProperties();
            }
        }
    }

    public bool HasSelectedRole => _selectedRole != null;
    public bool CanEditSelectedRole => _selectedRole != null && !_selectedRole.BuiltIn;
    public string SelectedRoleTitle => _selectedRole?.Name ?? "Chưa chọn vai trò";
    public string SelectedRoleMeta => _selectedRole == null
        ? ""
        : $"Mã vai trò: {_selectedRole.Id} | Phạm vi: {_selectedRole.ScopeLabel} | Loại: {_selectedRole.KindLabel}";
    public string SelectedRoleScopeHint => _selectedRole == null
        ? "Chọn một vai trò bên trái để xem hoặc chỉnh sửa quyền."
        : _selectedRole.Scope == RoleScope.System
            ? "Theo docs/rbac.md: Vai trò phạm vi System chỉ chứa các quyền hệ thống (6 quyền)."
            : "Theo docs/rbac.md: Vai trò phạm vi Item chỉ chứa các quyền tệp tin & thư mục (8 quyền).";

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
    public ICommand ConfirmCreateRoleCommand { get; }
    public ICommand CancelCreateRoleDialogCommand { get; }
    public ICommand DismissStatusCommand { get; }

    public RoleEditorViewModel(IDfsClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));

        RefreshCommand = new RelayCommand(async () => await LoadRolesAsync());
        SaveRolePermissionsCommand = new RelayCommand(async () => await SaveRolePermissionsAsync());
        ResetSelectionCommand = new RelayCommand(() =>
        {
            RebuildVisiblePermissions();
            HasUnsavedChanges = false;
        });

        OpenCreateRoleDialogCommand = new RelayCommand(() =>
        {
            NewRoleName = "";
            CreateRoleError = "";
            _newRoleScope = RoleScope.Item;
            OnPropertyChanged(nameof(IsNewRoleSystemScope));
            OnPropertyChanged(nameof(IsNewRoleItemScope));
            RebuildNewRolePermissions();
            IsCreateRoleDialogOpen = true;
        });

        ConfirmCreateRoleCommand = new RelayCommand(async () => await ConfirmCreateRoleAsync());
        CancelCreateRoleDialogCommand = new RelayCommand(() =>
        {
            CreateRoleError = "";
            IsCreateRoleDialogOpen = false;
        });
        DismissStatusCommand = new RelayCommand(() => StatusMessage = "");
    }

    public async Task LoadRolesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = "";
        StatusIsError = false;

        var previousSelectedId = SelectedRole?.Id;

        try
        {
            var rawRoles = await _client.ListRolesAsync();
            Roles.Clear();
            foreach (var role in rawRoles)
            {
                Roles.Add(new UiRoleItem(role));
            }

            OnPropertyChanged(nameof(FilteredRoles));
            SelectRoleAfterLoad(previousSelectedId);
        }
        catch (NotSupportedException)
        {
            LoadFallbackRoles(previousSelectedId);
        }
        catch (DfsException ex)
        {
            SetStatus($"Không thể tải danh sách vai trò: {ex.Message} ({ex.Code})", isError: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi tải danh sách vai trò: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SaveRolePermissionsAsync()
    {
        if (SelectedRole == null || SelectedRole.BuiltIn || IsBusy)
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
            catch (NotSupportedException)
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
        if (IsBusy) return;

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
            catch (NotSupportedException)
            {
                created = new RoleInfo(
                    $"r-custom-{Guid.NewGuid():N}"[..12],
                    trimmedName,
                    _newRoleScope,
                    BuiltIn: false,
                    new ValueList<string>(chosenPermissions));
            }

            var uiItem = new UiRoleItem(created);
            Roles.Add(uiItem);
            OnPropertyChanged(nameof(FilteredRoles));
            SelectedRole = uiItem;
            IsCreateRoleDialogOpen = false;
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
                new ValueList<string>([Permission.UserManage, Permission.GroupManage, Permission.RoleManage, Permission.ClusterView, Permission.ClusterManage, Permission.AuditView]))));
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.AuditorId, BuiltInRoles.Auditor, RoleScope.System, true,
                new ValueList<string>([Permission.ClusterView, Permission.AuditView]))));
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.OwnerId, BuiltInRoles.Owner, RoleScope.Item, true,
                new ValueList<string>([Permission.ItemList, Permission.FileRead, Permission.FileWrite, Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete, Permission.ItemShare, Permission.VersionManage]))));
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.EditorId, BuiltInRoles.Editor, RoleScope.Item, true,
                new ValueList<string>([Permission.ItemList, Permission.FileRead, Permission.FileWrite, Permission.ItemCreate, Permission.ItemRename, Permission.ItemDelete]))));
            Roles.Add(new UiRoleItem(new RoleInfo(BuiltInRoles.ViewerId, BuiltInRoles.Viewer, RoleScope.Item, true,
                new ValueList<string>([Permission.ItemList, Permission.FileRead]))));
            Roles.Add(new UiRoleItem(new RoleInfo("r-custom-01", "Custom_Auditor", RoleScope.System, false,
                new ValueList<string>([Permission.ClusterView, Permission.AuditView]))));
            Roles.Add(new UiRoleItem(new RoleInfo("r-custom-02", "Project_Reviewer", RoleScope.Item, false,
                new ValueList<string>([Permission.ItemList, Permission.FileRead]))));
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
                SelectedRole = match;
                return;
            }
        }

        SelectedRole = Roles.FirstOrDefault();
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

        var replacement = new UiRoleItem(updated);
        if (idx >= 0)
        {
            Roles[idx] = replacement;
        }
        else
        {
            Roles.Add(replacement);
        }

        OnPropertyChanged(nameof(FilteredRoles));
        SelectedRole = replacement;
    }

    private void RebuildVisiblePermissions()
    {
        VisiblePermissions.Clear();
        if (_selectedRole == null) return;

        var activeSet = new HashSet<string>(_selectedRole.Permissions, StringComparer.OrdinalIgnoreCase);
        var isEnabled = !_selectedRole.BuiltIn;

        foreach (var (key, desc, scope) in AllPermissionCatalog)
        {
            if (scope != _selectedRole.Scope) continue;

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
            if (scope != _newRoleScope) continue;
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
}
