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

public sealed class AdminPanelViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private bool _usersAreFallback = true;
    private bool _groupsAreFallback = true;
    private bool _grantsAreFallback = true;
    private int _selectedTabIndex;
    private string _statusMessage = "";
    private bool _statusIsError;

    // Create User Dialog
    private bool _isCreateUserDialogOpen;
    private string _newUsername = "";
    private string _newUserPassword = "";
    private string _newUserGroup = "";
    private UiAdminOption? _selectedCreateUserGroup;

    // Reset Password Dialog
    private bool _isResetPasswordDialogOpen;
    private UiUserItem? _selectedUserForReset;
    private string _newResetPassword = "";

    // Create Group Dialog
    private bool _isCreateGroupDialogOpen;
    private string _newGroupName = "";

    // Add Member to Group Dialog
    private bool _isAddMemberDialogOpen;
    private UiGroupItem? _selectedGroup;
    private string _addMemberUsername = "";
    private UiUserItem? _selectedMemberToAdd;

    // Create Grant Dialog
    private bool _isCreateGrantDialogOpen;
    private string _grantSubjectType = "User"; // "User" or "Group"
    private string _grantSubjectId = "";
    private UiAdminOption? _selectedGrantSubject;
    private string _grantRoleId = BuiltInRoles.EditorId;
    private UiRoleItem? _selectedGrantRole;
    private UiAdminOption? _selectedGrantPathOption;
    private string _grantPath = "";

    // Revoke Grant Confirmation
    private bool _isRevokeGrantConfirmOpen;
    private UiGrantItem? _pendingRevokeGrant;

    // Delete Group Confirmation
    private bool _isDeleteGroupConfirmOpen;
    private UiGroupItem? _pendingDeleteGroup;

    private static readonly IReadOnlyDictionary<string, string> PermissionDisplayNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Permission.UserManage] = "Quản lý người dùng",
        [Permission.GroupManage] = "Quản lý nhóm",
        [Permission.RoleManage] = "Quản lý vai trò & phân quyền",
        [Permission.ClusterView] = "Xem trạng thái cụm",
        [Permission.ClusterManage] = "Quản trị cụm",
        [Permission.AuditView] = "Xem nhật ký hệ thống",
        [Permission.ItemList] = "Xem danh sách",
        [Permission.FileRead] = "Đọc / tải xuống tệp",
        [Permission.FileWrite] = "Tải lên / ghi tệp",
        [Permission.ItemCreate] = "Tạo thư mục",
        [Permission.ItemRename] = "Đổi tên / di chuyển",
        [Permission.ItemDelete] = "Xóa",
        [Permission.ItemShare] = "Chia sẻ / cấp quyền",
        [Permission.VersionManage] = "Quản lý phiên bản"
    };

    public ObservableCollection<UiUserItem> Users { get; } = [];
    public ObservableCollection<UiGroupItem> Groups { get; } = [];
    public ObservableCollection<UiGrantItem> Grants { get; } = [];
    public ObservableCollection<UiAdminOption> CreateUserGroupOptions { get; } = [];
    public ObservableCollection<UiAdminOption> GrantSubjectOptions { get; } = [];
    public ObservableCollection<UiRoleItem> GrantRoleOptions { get; } = [];
    public IReadOnlyList<string> GrantSubjectTypes { get; } = ["User", "Group"];

    private string _searchUserQuery = "";
    private string _searchGroupQuery = "";

    public string SearchUserQuery
    {
        get => _searchUserQuery;
        set
        {
            if (SetProperty(ref _searchUserQuery, value))
            {
                OnPropertyChanged(nameof(FilteredUsers));
                OnPropertyChanged(nameof(IsUsersEmpty));
            }
        }
    }

    public string SearchGroupQuery
    {
        get => _searchGroupQuery;
        set
        {
            if (SetProperty(ref _searchGroupQuery, value))
            {
                OnPropertyChanged(nameof(FilteredGroups));
                OnPropertyChanged(nameof(IsGroupsEmpty));
            }
        }
    }

    public IEnumerable<UiUserItem> FilteredUsers => string.IsNullOrWhiteSpace(_searchUserQuery)
        ? Users
        : Users.Where(u => u.Username.Contains(_searchUserQuery.Trim(), StringComparison.OrdinalIgnoreCase)
            || u.Id.Contains(_searchUserQuery.Trim(), StringComparison.OrdinalIgnoreCase));

    public IEnumerable<UiGroupItem> FilteredGroups => string.IsNullOrWhiteSpace(_searchGroupQuery)
        ? Groups
        : Groups.Where(g => g.Name.Contains(_searchGroupQuery.Trim(), StringComparison.OrdinalIgnoreCase)
            || g.Id.Contains(_searchGroupQuery.Trim(), StringComparison.OrdinalIgnoreCase));

    public bool IsUsersEmpty => !FilteredUsers.Any();
    public bool IsGroupsEmpty => !FilteredGroups.Any();
    public bool IsGrantsEmpty => Grants.Count == 0;

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                OnPropertyChanged(nameof(IsUsersTabSelected));
                OnPropertyChanged(nameof(IsGroupsTabSelected));
                OnPropertyChanged(nameof(IsGrantsTabSelected));
                OnPropertyChanged(nameof(IsRolesTabSelected));
                OnPropertyChanged(nameof(CurrentSectionTitle));
                OnPropertyChanged(nameof(CurrentSectionDescription));
            }
        }
    }

    public string CurrentSectionTitle => _selectedTabIndex switch
    {
        1 => "Quản lý Nhóm",
        2 => "Phân quyền truy cập",
        3 => "Vai trò & Quyền hạn",
        _ => "Quản lý Người dùng"
    };

    public string CurrentSectionDescription => _selectedTabIndex switch
    {
        1 => "Tạo nhóm làm việc và thêm hoặc xóa thành viên để chia sẻ quyền đồng loạt.",
        2 => "Cấp và thu hồi quyền truy cập (Hệ thống hoặc Thư mục/Tệp) cho từng Người dùng hoặc Nhóm.",
        3 => "Tạo và tùy chỉnh bộ quyền tách biệt giữa phạm vi Hệ thống và Thư mục/Tệp.",
        _ => "Tạo tài khoản mới, đặt lại mật khẩu và khóa/mở khóa quyền đăng nhập."
    };

    public bool IsUsersTabSelected => _selectedTabIndex == 0;
    public bool IsGroupsTabSelected => _selectedTabIndex == 1;
    public bool IsGrantsTabSelected => _selectedTabIndex == 2;
    public bool IsRolesTabSelected => _selectedTabIndex == 3;

    public RoleEditorViewModel RoleEditorVm { get; }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusMessage));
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

    public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);
    public string StatusBackground => _statusIsError ? "#FEF2F2" : "#ECFDF5";
    public string StatusBorderBrush => _statusIsError ? "#FCA5A5" : "#A7F3D0";
    public string StatusForeground => _statusIsError ? "#991B1B" : "#065F46";

    // Create User Dialog Props
    public bool IsCreateUserDialogOpen
    {
        get => _isCreateUserDialogOpen;
        set => SetProperty(ref _isCreateUserDialogOpen, value);
    }

    public string NewUsername
    {
        get => _newUsername;
        set => SetProperty(ref _newUsername, value);
    }

    public string NewUserPassword
    {
        get => _newUserPassword;
        set => SetProperty(ref _newUserPassword, value);
    }

    public string NewUserGroup
    {
        get => _newUserGroup;
        set => SetProperty(ref _newUserGroup, value);
    }

    public UiAdminOption? SelectedCreateUserGroup
    {
        get => _selectedCreateUserGroup;
        set
        {
            if (SetProperty(ref _selectedCreateUserGroup, value))
            {
                NewUserGroup = value?.Id ?? "";
            }
        }
    }

    // Reset Password Dialog Props
    public bool IsResetPasswordDialogOpen
    {
        get => _isResetPasswordDialogOpen;
        set => SetProperty(ref _isResetPasswordDialogOpen, value);
    }

    public UiUserItem? SelectedUserForReset
    {
        get => _selectedUserForReset;
        set => SetProperty(ref _selectedUserForReset, value);
    }

    public string NewResetPassword
    {
        get => _newResetPassword;
        set => SetProperty(ref _newResetPassword, value);
    }

    // Create Group Dialog Props
    public bool IsCreateGroupDialogOpen
    {
        get => _isCreateGroupDialogOpen;
        set => SetProperty(ref _isCreateGroupDialogOpen, value);
    }

    public string NewGroupName
    {
        get => _newGroupName;
        set => SetProperty(ref _newGroupName, value);
    }

    // Add Member Dialog Props
    public bool IsAddMemberDialogOpen
    {
        get => _isAddMemberDialogOpen;
        set => SetProperty(ref _isAddMemberDialogOpen, value);
    }

    private string _grantFilter = "all"; // "all" | "group" | "user"
    private string _searchGrantQuery = "";

    public string SearchGrantQuery
    {
        get => _searchGrantQuery;
        set
        {
            if (SetProperty(ref _searchGrantQuery, value))
            {
                OnPropertyChanged(nameof(FilteredGrants));
                OnPropertyChanged(nameof(IsFilteredGrantsEmpty));
            }
        }
    }

    public string GrantFilter
    {
        get => _grantFilter;
        set
        {
            if (SetProperty(ref _grantFilter, value))
            {
                OnPropertyChanged(nameof(FilteredGrants));
                OnPropertyChanged(nameof(IsFilteredGrantsEmpty));
                OnPropertyChanged(nameof(AllGrantFilterBackground));
                OnPropertyChanged(nameof(GroupGrantFilterBackground));
                OnPropertyChanged(nameof(UserGrantFilterBackground));
            }
        }
    }

    public string AllGrantFilterBackground => _grantFilter == "all" ? "#E0F2FE" : "Transparent";
    public string GroupGrantFilterBackground => _grantFilter == "group" ? "#E0F2FE" : "Transparent";
    public string UserGrantFilterBackground => _grantFilter == "user" ? "#E0F2FE" : "Transparent";

    public IEnumerable<UiGrantItem> FilteredGrants
    {
        get
        {
            IEnumerable<UiGrantItem> query = _grantFilter switch
            {
                "group" => Grants.Where(g => g.IsGroupGrant),
                "user" => Grants.Where(g => !g.IsGroupGrant),
                _ => Grants
            };

            if (!string.IsNullOrWhiteSpace(_searchGrantQuery))
            {
                var kw = _searchGrantQuery.Trim();
                query = query.Where(g =>
                    g.SubjectCleanName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || g.SubjectDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || g.RoleDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || g.TargetDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || g.Id.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }

            return query;
        }
    }

    public bool IsFilteredGrantsEmpty => !FilteredGrants.Any();

    // Grant summary statistics
    public int TotalGrantsCount => Grants.Count;
    public int SystemGrantsCount => Grants.Count(g => g.IsSystemScope);
    public int FolderGrantsCount => Grants.Count(g => !g.IsSystemScope);
    public int GrantSubjectsCount => Grants
        .Select(g => $"{g.SubjectType}:{g.SubjectId ?? g.Subject}")
        .Distinct(StringComparer.Ordinal)
        .Count();

    private void NotifyGrantStats()
    {
        OnPropertyChanged(nameof(TotalGrantsCount));
        OnPropertyChanged(nameof(SystemGrantsCount));
        OnPropertyChanged(nameof(FolderGrantsCount));
        OnPropertyChanged(nameof(GrantSubjectsCount));
    }

    public UiGroupItem? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                OnPropertyChanged(nameof(HasSelectedGroup));
                OnPropertyChanged(nameof(SelectedGroupGrants));
                OnPropertyChanged(nameof(HasSelectedGroupGrants));
            }
        }
    }

    public bool HasSelectedGroup => _selectedGroup != null;

    public IReadOnlyList<UiGrantItem> SelectedGroupGrants => _selectedGroup is null
        ? []
        : Grants.Where(g =>
                g.IsGroupGrant &&
                (string.Equals(g.SubjectId, _selectedGroup.Id, StringComparison.Ordinal)
                 || string.Equals(g.SubjectCleanName, _selectedGroup.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    public bool HasSelectedGroupGrants => SelectedGroupGrants.Count > 0;

    public int TotalUsersCount => Users.Count;
    public int ActiveUsersCount => Users.Count(u => !u.Disabled);
    public int DisabledUsersCount => Users.Count(u => u.Disabled);

    public string AddMemberUsername
    {
        get => _addMemberUsername;
        set
        {
            if (SetProperty(ref _addMemberUsername, value)
                && _selectedMemberToAdd != null
                && !string.Equals(_selectedMemberToAdd.Id, value, StringComparison.Ordinal))
            {
                _selectedMemberToAdd = null;
                OnPropertyChanged(nameof(SelectedMemberToAdd));
            }
        }
    }

    public UiUserItem? SelectedMemberToAdd
    {
        get => _selectedMemberToAdd;
        set
        {
            if (SetProperty(ref _selectedMemberToAdd, value) && value != null)
            {
                AddMemberUsername = value.Id;
            }
        }
    }

    // Create Grant Dialog Props
    public bool IsCreateGrantDialogOpen
    {
        get => _isCreateGrantDialogOpen;
        set => SetProperty(ref _isCreateGrantDialogOpen, value);
    }

    public string GrantSubjectType
    {
        get => _grantSubjectType;
        set
        {
            if (SetProperty(ref _grantSubjectType, value))
            {
                OnPropertyChanged(nameof(IsGrantSubjectGroup));
                OnPropertyChanged(nameof(GrantSubjectUserBackground));
                OnPropertyChanged(nameof(GrantSubjectUserForeground));
                OnPropertyChanged(nameof(GrantSubjectGroupBackground));
                OnPropertyChanged(nameof(GrantSubjectGroupForeground));
                RebuildGrantSubjectOptions();
            }
        }
    }

    public bool IsGrantSubjectGroup => string.Equals(_grantSubjectType?.Trim(), "Group", StringComparison.OrdinalIgnoreCase);
    public string GrantSubjectUserBackground => IsGrantSubjectGroup ? "Transparent" : "#0284C7";
    public string GrantSubjectUserForeground => IsGrantSubjectGroup ? "#334155" : "#FFFFFF";
    public string GrantSubjectGroupBackground => IsGrantSubjectGroup ? "#7C3AED" : "Transparent";
    public string GrantSubjectGroupForeground => IsGrantSubjectGroup ? "#FFFFFF" : "#334155";

    public string GrantSubjectId
    {
        get => _grantSubjectId;
        set => SetProperty(ref _grantSubjectId, value);
    }

    public UiAdminOption? SelectedGrantSubject
    {
        get => _selectedGrantSubject;
        set
        {
            if (SetProperty(ref _selectedGrantSubject, value))
            {
                GrantSubjectId = value?.Id ?? "";
            }
        }
    }

    public string GrantRoleId
    {
        get => _grantRoleId;
        set => SetProperty(ref _grantRoleId, value);
    }

    public UiRoleItem? SelectedGrantRole
    {
        get => _selectedGrantRole;
        set
        {
            if (SetProperty(ref _selectedGrantRole, value))
            {
                if (value != null)
                {
                    GrantRoleId = value.Id;
                    if (value.Scope == RoleScope.System)
                    {
                        SelectedGrantPathOption = null;
                        GrantPath = "";
                    }
                    else if (string.IsNullOrWhiteSpace(GrantPath))
                    {
                        SelectedGrantPathOption = GrantPathOptions.FirstOrDefault();
                    }
                }
                OnPropertyChanged(nameof(IsGrantPathEnabled));
                OnPropertyChanged(nameof(GrantPathHint));
                OnPropertyChanged(nameof(CanConfirmCreateGrant));
                OnPropertyChanged(nameof(SelectedGrantRolePermissionLabels));
                OnPropertyChanged(nameof(HasSelectedGrantRolePermissions));
                OnPropertyChanged(nameof(SelectedGrantRoleSummary));
            }
        }
    }

    public IReadOnlyList<string> SelectedGrantRolePermissionLabels => _selectedGrantRole is null
        ? []
        : _selectedGrantRole.Permissions
            .Select(p => PermissionDisplayNames.TryGetValue(p, out var label) ? label : p)
            .ToList();

    public bool HasSelectedGrantRolePermissions => SelectedGrantRolePermissionLabels.Count > 0;

    public string SelectedGrantRoleSummary => _selectedGrantRole is null
        ? "Chưa chọn vai trò."
        : _selectedGrantRole.Scope == RoleScope.System
            ? $"Vai trò '{_selectedGrantRole.Name}' áp dụng trên toàn hệ thống, gồm {_selectedGrantRole.Permissions.Count} quyền:"
            : $"Vai trò '{_selectedGrantRole.Name}' áp dụng cho thư mục được chọn và toàn bộ thư mục con, gồm {_selectedGrantRole.Permissions.Count} quyền:";

    public ObservableCollection<UiAdminOption> GrantPathOptions { get; } = [];
    public bool HasGrantPathOptions => GrantPathOptions.Count > 0;

    public UiAdminOption? SelectedGrantPathOption
    {
        get => _selectedGrantPathOption;
        set
        {
            if (SetProperty(ref _selectedGrantPathOption, value))
            {
                GrantPath = value?.Id ?? "";
            }
        }
    }

    public bool IsGrantPathEnabled => SelectedGrantRole?.Scope != RoleScope.System;
    public bool CanConfirmCreateGrant => !IsGrantPathEnabled || !string.IsNullOrWhiteSpace(GrantPath);
    public string GrantPathHint => IsGrantPathEnabled
        ? "Chọn thư mục / không gian áp dụng:"
        : "Vai trò phạm vi System áp dụng toàn hệ thống (không cần thư mục):";

    public string GrantPath
    {
        get => _grantPath;
        set
        {
            if (SetProperty(ref _grantPath, value))
            {
                OnPropertyChanged(nameof(CanConfirmCreateGrant));
            }
        }
    }

    // Revoke Grant Confirmation Props
    public bool IsRevokeGrantConfirmOpen
    {
        get => _isRevokeGrantConfirmOpen;
        set => SetProperty(ref _isRevokeGrantConfirmOpen, value);
    }

    public UiGrantItem? PendingRevokeGrant
    {
        get => _pendingRevokeGrant;
        private set
        {
            if (SetProperty(ref _pendingRevokeGrant, value))
            {
                OnPropertyChanged(nameof(RevokeGrantConfirmMessage));
            }
        }
    }

    public string RevokeGrantConfirmMessage => _pendingRevokeGrant is null
        ? ""
        : $"Thu hồi vai trò '{_pendingRevokeGrant.RoleDisplay}' của {_pendingRevokeGrant.SubjectTypeLabel.ToLowerInvariant()} '{_pendingRevokeGrant.SubjectCleanName}' trên '{_pendingRevokeGrant.TargetDisplay}'?";

    // Delete Group Confirmation Props
    public bool IsDeleteGroupConfirmOpen
    {
        get => _isDeleteGroupConfirmOpen;
        set => SetProperty(ref _isDeleteGroupConfirmOpen, value);
    }

    public UiGroupItem? PendingDeleteGroup
    {
        get => _pendingDeleteGroup;
        private set
        {
            if (SetProperty(ref _pendingDeleteGroup, value))
            {
                OnPropertyChanged(nameof(DeleteGroupConfirmMessage));
            }
        }
    }

    public string DeleteGroupConfirmMessage => _pendingDeleteGroup is null
        ? ""
        : $"Bạn có chắc chắn muốn xóa nhóm '{_pendingDeleteGroup.Name}' ({_pendingDeleteGroup.Members.Count} thành viên)? Các quyền đã cấp cho nhóm này sẽ không còn hiệu lực.";

    // Commands
    public ICommand RefreshCommand { get; }
    public ICommand DismissStatusCommand { get; }

    // User Commands
    public ICommand OpenCreateUserDialogCommand { get; }
    public ICommand ConfirmCreateUserCommand { get; }
    public ICommand CancelCreateUserCommand { get; }

    public ICommand ToggleUserDisabledCommand { get; }
    public ICommand OpenResetPasswordDialogCommand { get; }
    public ICommand ConfirmResetPasswordCommand { get; }
    public ICommand CancelResetPasswordCommand { get; }

    // Group Commands
    public ICommand OpenCreateGroupDialogCommand { get; }
    public ICommand ConfirmCreateGroupCommand { get; }
    public ICommand CancelCreateGroupCommand { get; }
    public ICommand DeleteGroupCommand { get; }
    public ICommand ConfirmDeleteGroupCommand { get; }
    public ICommand CancelDeleteGroupCommand { get; }
    public ICommand GoToGrantsFromGroupCommand { get; }

    public ICommand OpenAddMemberDialogCommand { get; }
    public ICommand ConfirmAddMemberCommand { get; }
    public ICommand CancelAddMemberCommand { get; }
    public ICommand RemoveMemberCommand { get; }

    // Grant Commands
    public ICommand OpenCreateGrantDialogCommand { get; }
    public ICommand SetGrantFilterCommand { get; }
    public ICommand SetGrantSubjectTypeCommand { get; }
    public ICommand ConfirmCreateGrantCommand { get; }
    public ICommand CancelCreateGrantCommand { get; }
    public ICommand RevokeGrantCommand { get; }
    public ICommand ConfirmRevokeGrantCommand { get; }
    public ICommand CancelRevokeGrantCommand { get; }

    public AdminPanelViewModel(IDfsClient client, bool canManageRoles = true)
    {
        _client = client;
        RoleEditorVm = new RoleEditorViewModel(_client, canManageRoles);

        RefreshCommand = new RelayCommand(async () => await LoadDataAsync());
        DismissStatusCommand = new RelayCommand(() => StatusMessage = "");

        // User
        OpenCreateUserDialogCommand = new RelayCommand(() =>
        {
            NewUsername = "";
            NewUserPassword = "";
            RebuildCreateUserGroupOptions();
            SelectedCreateUserGroup = CreateUserGroupOptions.FirstOrDefault();
            NewUserGroup = "";
            IsCreateUserDialogOpen = true;
        });
        ConfirmCreateUserCommand = new RelayCommand(async () => await ExecuteCreateUserAsync());
        CancelCreateUserCommand = new RelayCommand(() => IsCreateUserDialogOpen = false);

        ToggleUserDisabledCommand = new RelayCommand(async param =>
        {
            if (param is UiUserItem user) await ExecuteToggleDisableAsync(user);
        });

        OpenResetPasswordDialogCommand = new RelayCommand(param =>
        {
            if (param is UiUserItem user)
            {
                SelectedUserForReset = user;
                NewResetPassword = "";
                IsResetPasswordDialogOpen = true;
            }
        });
        ConfirmResetPasswordCommand = new RelayCommand(async () => await ExecuteResetPasswordAsync());
        CancelResetPasswordCommand = new RelayCommand(() => IsResetPasswordDialogOpen = false);

        // Group
        OpenCreateGroupDialogCommand = new RelayCommand(() =>
        {
            NewGroupName = "";
            IsCreateGroupDialogOpen = true;
        });
        ConfirmCreateGroupCommand = new RelayCommand(async () => await ExecuteCreateGroupAsync());
        CancelCreateGroupCommand = new RelayCommand(() => IsCreateGroupDialogOpen = false);
        DeleteGroupCommand = new RelayCommand(param =>
        {
            var target = param as UiGroupItem ?? SelectedGroup;
            if (target != null)
            {
                PendingDeleteGroup = target;
                IsDeleteGroupConfirmOpen = true;
            }
        });
        ConfirmDeleteGroupCommand = new RelayCommand(async () =>
        {
            var target = PendingDeleteGroup;
            IsDeleteGroupConfirmOpen = false;
            PendingDeleteGroup = null;
            if (target != null)
            {
                await ExecuteDeleteGroupAsync(target);
            }
        });
        CancelDeleteGroupCommand = new RelayCommand(() =>
        {
            IsDeleteGroupConfirmOpen = false;
            PendingDeleteGroup = null;
        });
        GoToGrantsFromGroupCommand = new RelayCommand(() =>
        {
            if (SelectedGroup != null)
            {
                GrantFilter = "group";
                SearchGrantQuery = SelectedGroup.Name;
            }
            SelectedTabIndex = 2;
        });

        OpenAddMemberDialogCommand = new RelayCommand(param =>
        {
            if (param is UiGroupItem group)
            {
                SelectedGroup = group;
                SelectedMemberToAdd = Users.FirstOrDefault(u => !group.Members.Contains(u.Id) && !group.Members.Contains(u.Username))
                    ?? Users.FirstOrDefault();
                AddMemberUsername = SelectedMemberToAdd?.Id ?? "";
                IsAddMemberDialogOpen = true;
            }
        });
        ConfirmAddMemberCommand = new RelayCommand(async () => await ExecuteAddMemberAsync());
        CancelAddMemberCommand = new RelayCommand(() => IsAddMemberDialogOpen = false);

        RemoveMemberCommand = new RelayCommand(async param =>
        {
            if (SelectedGroup == null) return;
            if (param is UiAdminOption option)
            {
                await ExecuteRemoveMemberAsync(SelectedGroup, option.Id);
            }
            else if (param is string memberIdOrName)
            {
                await ExecuteRemoveMemberAsync(SelectedGroup, memberIdOrName);
            }
        });

        // Grant
        OpenCreateGrantDialogCommand = new RelayCommand(async () => await OpenCreateGrantDialogAsync());
        SetGrantFilterCommand = new RelayCommand(param =>
        {
            if (param is string filter)
            {
                GrantFilter = filter;
            }
        });
        ConfirmCreateGrantCommand = new RelayCommand(async () => await ExecuteCreateGrantAsync());
        CancelCreateGrantCommand = new RelayCommand(() => IsCreateGrantDialogOpen = false);
        SetGrantSubjectTypeCommand = new RelayCommand(param =>
        {
            if (param is string subjectType)
            {
                GrantSubjectType = subjectType;
            }
        });

        RevokeGrantCommand = new RelayCommand(param =>
        {
            if (param is UiGrantItem grant) RequestRevokeGrant(grant);
        });
        ConfirmRevokeGrantCommand = new RelayCommand(async () =>
        {
            var grant = PendingRevokeGrant;
            IsRevokeGrantConfirmOpen = false;
            PendingRevokeGrant = null;
            if (grant != null) await ExecuteRevokeGrantAsync(grant);
        });
        CancelRevokeGrantCommand = new RelayCommand(() =>
        {
            IsRevokeGrantConfirmOpen = false;
            PendingRevokeGrant = null;
        });

        Grants.CollectionChanged += (_, _) =>
        {
            NotifyGrantStats();
            OnPropertyChanged(nameof(SelectedGroupGrants));
            OnPropertyChanged(nameof(HasSelectedGroupGrants));
        };

        if (IsDemoFakeClient(_client))
        {
            LoadFallbackSamples();
        }
    }

    private static bool IsDemoFakeClient(IDfsClient client) =>
        client.GetType().FullName?.StartsWith("Dfs.Fakes.", StringComparison.Ordinal) == true;

    public async Task LoadDataAsync()
    {
        StatusMessage = "Đang đồng bộ dữ liệu quản trị từ Metadata Server...";
        StatusIsError = false;

        IReadOnlyList<UserInfo>? rawUsers = null;
        IReadOnlyList<GroupInfo>? rawGroups = null;
        IReadOnlyList<GrantInfo>? rawGrants = null;

        try
        {
            rawUsers = await _client.ListUsersAsync();
            _usersAreFallback = false;
            Users.Clear();
            foreach (var u in rawUsers) Users.Add(new UiUserItem(u));
        }
        catch (NotSupportedException)
        {
            // Demo client fallback
        }
        catch (Exception ex)
        {
            ClearRemainingFallbackData();
            StatusMessage = $"Lỗi đồng bộ người dùng: {ex.Message}";
            StatusIsError = true;
            NotifyListStates();
            return;
        }

        try
        {
            rawGroups = await _client.ListGroupsAsync();
            _groupsAreFallback = false;
            var prevGroupId = SelectedGroup?.Id;
            Groups.Clear();
            foreach (var g in rawGroups) Groups.Add(new UiGroupItem(g));
            SelectedGroup = Groups.FirstOrDefault(g => g.Id == prevGroupId) ?? Groups.FirstOrDefault();
        }
        catch (NotSupportedException) { }
        catch (Exception ex)
        {
            ClearRemainingFallbackData();
            StatusMessage = $"Lỗi đồng bộ nhóm: {ex.Message}";
            StatusIsError = true;
            NotifyListStates();
            return;
        }

        if (!RoleEditorVm.HasUnsavedChanges)
        {
            await RoleEditorVm.LoadRolesAsync();
        }

        try
        {
            rawGrants = await _client.ListGrantsAsync();
            _grantsAreFallback = false;
            var itemGrants = await LoadItemGrantsAsync();
            var mergedGrants = rawGrants
                .Concat(itemGrants)
                .GroupBy(g => g.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(g => g.Path is null ? 0 : 1)
                .ThenBy(g => g.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            RebuildGrantsWithDisplayNames(mergedGrants);
        }
        catch (NotSupportedException) { }
        catch (Exception ex)
        {
            ClearRemainingFallbackData();
            StatusMessage = $"Lỗi đồng bộ quyền: {ex.Message}";
            StatusIsError = true;
            NotifyListStates();
            return;
        }

        ResolveUserAndGroupDisplayNames();
        RebuildCreateUserGroupOptions();
        RebuildGrantSubjectOptions();
        NotifyListStates();

        StatusMessage = !RoleEditorVm.HasUnsavedChanges
            ? "Đồng bộ dữ liệu Quản trị viên thành công."
            : "Đã đồng bộ Users/Groups/Grants (giữ nguyên thay đổi vai trò chưa lưu).";
        StatusIsError = false;
    }

    private async Task OpenCreateGrantDialogAsync()
    {
        if (RoleEditorVm.Roles.Count == 0)
        {
            await RoleEditorVm.LoadRolesAsync();
        }

        RebuildGrantRoleOptions();
        await LoadGrantPathOptionsAsync();

        GrantSubjectType = "User";
        RebuildGrantSubjectOptions();
        SelectedGrantRole = GrantRoleOptions.FirstOrDefault(r => r.Id == BuiltInRoles.EditorId)
            ?? GrantRoleOptions.FirstOrDefault();
        if (SelectedGrantRole == null)
        {
            GrantRoleId = BuiltInRoles.EditorId;
            SelectedGrantPathOption = GrantPathOptions.FirstOrDefault();
        }
        else if (SelectedGrantRole.Scope != RoleScope.System)
        {
            SelectedGrantPathOption = GrantPathOptions.FirstOrDefault();
        }
        IsCreateGrantDialogOpen = true;
    }

    private async Task LoadGrantPathOptionsAsync()
    {
        GrantPathOptions.Clear();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue(("/", 0));
        visited.Add("/");

        const int maxDepth = 3;
        const int maxFolders = 100;
        var discovered = new List<string>();

        try
        {
            while (queue.Count > 0 && discovered.Count < maxFolders)
            {
                var (currentDir, depth) = queue.Dequeue();
                IReadOnlyList<ItemInfo> children;
                try
                {
                    children = await _client.ListDirAsync(currentDir);
                }
                catch
                {
                    continue;
                }

                foreach (var child in children.Where(i => i.Kind == ItemKind.Folder).OrderBy(i => i.Path))
                {
                    if (!visited.Add(child.Path))
                    {
                        continue;
                    }

                    discovered.Add(child.Path);
                    if (depth + 1 < maxDepth && discovered.Count < maxFolders)
                    {
                        queue.Enqueue((child.Path, depth + 1));
                    }
                }
            }
        }
        catch
        {
            // Keep whatever paths were discovered
        }

        foreach (var folderPath in discovered.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            GrantPathOptions.Add(new UiAdminOption(folderPath, folderPath));
        }

        OnPropertyChanged(nameof(HasGrantPathOptions));
        OnPropertyChanged(nameof(CanConfirmCreateGrant));
    }

    /// <summary>
    /// Backend ListGrants without a path only returns system-scope grants (item_id IS NULL),
    /// so folder-scope grants must be fetched per folder and merged on the client.
    /// </summary>
    private async Task<IReadOnlyList<GrantInfo>> LoadItemGrantsAsync()
    {
        await LoadGrantPathOptionsAsync();
        var itemGrants = new List<GrantInfo>();
        foreach (var folder in GrantPathOptions.ToList())
        {
            try
            {
                itemGrants.AddRange(await _client.ListGrantsAsync(folder.Id));
            }
            catch (NotSupportedException)
            {
                break;
            }
            catch (Exception)
            {
                // Folder may have been removed or is not shareable; skip it and keep the rest.
            }
        }

        return itemGrants;
    }

    private void RebuildGrantRoleOptions()
    {
        var previous = SelectedGrantRole;
        GrantRoleOptions.Clear();
        foreach (var role in RoleEditorVm.Roles
                     .OrderBy(r => r.Scope == RoleScope.System ? 1 : 0)
                     .ThenBy(r => r.BuiltIn ? 0 : 1)
                     .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            GrantRoleOptions.Add(role);
        }

        if (previous != null && GrantRoleOptions.Contains(previous))
        {
            SelectedGrantRole = previous;
        }
    }

    private void RequestRevokeGrant(UiGrantItem grant)
    {
        if (!grant.CanRevoke)
        {
            SetStatus("Không thể thu hồi quyền kế thừa từ thư mục cha.", isError: true);
            return;
        }

        PendingRevokeGrant = grant;
        IsRevokeGrantConfirmOpen = true;
    }

    private async Task ExecuteDeleteGroupAsync(UiGroupItem group)
    {
        try
        {
            try
            {
                await _client.DeleteGroupAsync(group.Id);
            }
            catch (NotSupportedException) when (IsDemoFakeClient(_client))
            {
                // Offline demo fallback for FakeDfsClient
            }

            Groups.Remove(group);
            for (int i = Grants.Count - 1; i >= 0; i--)
            {
                var g = Grants[i];
                if ((g.SubjectType == SubjectType.Group && string.Equals(g.SubjectId, group.Id, StringComparison.Ordinal))
                    || string.Equals(g.Subject, $"Group: {group.Id}", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(g.Subject, $"Group: {group.Name}", StringComparison.OrdinalIgnoreCase))
                {
                    Grants.RemoveAt(i);
                }
            }

            foreach (var user in Users)
            {
                user.GroupIds.Remove(group.Id);
                user.GroupIds.Remove(group.Name);
            }

            if (ReferenceEquals(SelectedGroup, group))
            {
                SelectedGroup = Groups.FirstOrDefault();
            }

            ResolveUserAndGroupDisplayNames();
            RebuildCreateUserGroupOptions();
            RebuildGrantSubjectOptions();
            NotifyListStates();
            SetStatus($"Đã xóa nhóm '{group.Name}' thành công.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi xóa nhóm: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteCreateUserAsync()
    {
        var username = NewUsername?.Trim();
        var password = NewUserPassword;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            SetStatus("Tên đăng nhập và mật khẩu không được để trống.", isError: true);
            return;
        }

        IsCreateUserDialogOpen = false;
        var selectedGroupId = SelectedCreateUserGroup?.Id;
        var groupLabel = string.IsNullOrWhiteSpace(selectedGroupId)
            ? (string.IsNullOrWhiteSpace(NewUserGroup) ? "Không có" : NewUserGroup.Trim())
            : (Groups.FirstOrDefault(g => g.Id == selectedGroupId)?.Name ?? selectedGroupId);

        try
        {
            UserInfo created;
            try
            {
                created = await _client.CreateUserAsync(username, password);
                if (!string.IsNullOrWhiteSpace(selectedGroupId))
                {
                    try
                    {
                        await _client.SetGroupMemberAsync(selectedGroupId, created.Id, member: true);
                        var targetGroup = Groups.FirstOrDefault(g => g.Id == selectedGroupId);
                        if (targetGroup != null && !targetGroup.Members.Contains(created.Id))
                        {
                            targetGroup.Members.Add(created.Id);
                        }
                    }
                    catch (NotSupportedException) { }
                }
            }
            catch (NotSupportedException)
            {
                var groups = string.IsNullOrWhiteSpace(NewUserGroup) ? Array.Empty<string>() : [NewUserGroup.Trim()];
                created = new UserInfo($"u-{Guid.NewGuid():N}"[..8], username, false, new ValueList<string>(groups));
            }

            var uiUser = new UiUserItem(created);
            if (!string.IsNullOrWhiteSpace(selectedGroupId))
            {
                if (!uiUser.GroupIds.Contains(selectedGroupId))
                    uiUser.GroupIds.Add(selectedGroupId);
                uiUser.GroupsText = groupLabel;
            }
            Users.Insert(0, uiUser);
            ResolveUserAndGroupDisplayNames();
            RebuildGrantSubjectOptions();
            NotifyListStates();
            SetStatus($"Đã tạo người dùng '{username}' thành công. Bạn có thể tạo thư mục riêng trong Trình duyệt tệp và cấp quyền tại mục Phân quyền truy cập.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi tạo người dùng: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteToggleDisableAsync(UiUserItem user)
    {
        var targetState = !user.Disabled;
        try
        {
            try
            {
                await _client.SetUserDisabledAsync(user.Id, targetState);
            }
            catch (NotSupportedException) { }

            user.Disabled = targetState;
            OnPropertyChanged(nameof(ActiveUsersCount));
            OnPropertyChanged(nameof(DisabledUsersCount));
            SetStatus($"Đã {(targetState ? "khóa" : "kích hoạt lại")} tài khoản '{user.Username}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi khóa tài khoản: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteResetPasswordAsync()
    {
        if (SelectedUserForReset == null) return;
        var newPass = NewResetPassword;
        if (string.IsNullOrEmpty(newPass))
        {
            SetStatus("Mật khẩu mới không được để trống.", isError: true);
            return;
        }

        IsResetPasswordDialogOpen = false;
        var user = SelectedUserForReset;

        try
        {
            try
            {
                await _client.ResetPasswordAsync(user.Id, newPass);
            }
            catch (NotSupportedException) { }

            SetStatus($"Đã đặt lại mật khẩu cho '{user.Username}' thành công.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi đổi mật khẩu: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteCreateGroupAsync()
    {
        var groupName = NewGroupName?.Trim();
        if (string.IsNullOrWhiteSpace(groupName))
        {
            SetStatus("Tên nhóm không được để trống.", isError: true);
            return;
        }

        IsCreateGroupDialogOpen = false;

        try
        {
            GroupInfo created;
            try
            {
                created = await _client.CreateGroupAsync(groupName);
            }
            catch (NotSupportedException)
            {
                created = new GroupInfo($"g-{Guid.NewGuid():N}"[..8], groupName, new ValueList<string>());
            }

            Groups.Insert(0, new UiGroupItem(created));
            RebuildCreateUserGroupOptions();
            RebuildGrantSubjectOptions();
            NotifyListStates();
            SetStatus($"Đã tạo nhóm '{groupName}' thành công.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi tạo nhóm: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteAddMemberAsync()
    {
        if (SelectedGroup == null) return;
        var rawInput = AddMemberUsername?.Trim();
        var matchedUser = SelectedMemberToAdd
            ?? Users.FirstOrDefault(u => string.Equals(u.Id, rawInput, StringComparison.Ordinal)
                || string.Equals(u.Username, rawInput, StringComparison.OrdinalIgnoreCase));
        var memberId = matchedUser?.Id ?? rawInput;

        if (string.IsNullOrWhiteSpace(memberId))
        {
            SetStatus("Vui lòng chọn người dùng cần thêm vào nhóm.", isError: true);
            return;
        }

        IsAddMemberDialogOpen = false;
        var grp = SelectedGroup;

        try
        {
            try
            {
                await _client.SetGroupMemberAsync(grp.Id, memberId, member: true);
            }
            catch (NotSupportedException) { }

            if (!grp.Members.Contains(memberId))
            {
                grp.Members.Add(memberId);
                if (matchedUser != null && !matchedUser.GroupIds.Contains(grp.Id))
                {
                    matchedUser.GroupIds.Add(grp.Id);
                }
                ResolveUserAndGroupDisplayNames();
            }
            var displayName = matchedUser != null ? $"{matchedUser.Username} ({matchedUser.Id})" : memberId;
            SetStatus($"Đã thêm '{displayName}' vào nhóm '{grp.Name}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi thêm thành viên: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteRemoveMemberAsync(UiGroupItem grp, string memberId)
    {
        try
        {
            try
            {
                await _client.SetGroupMemberAsync(grp.Id, memberId, member: false);
            }
            catch (NotSupportedException) { }

            grp.Members.Remove(memberId);
            var matchedUser = Users.FirstOrDefault(u => string.Equals(u.Id, memberId, StringComparison.Ordinal)
                || string.Equals(u.Username, memberId, StringComparison.OrdinalIgnoreCase));
            if (matchedUser != null)
            {
                matchedUser.GroupIds.Remove(grp.Id);
                matchedUser.GroupIds.Remove(grp.Name);
            }
            ResolveUserAndGroupDisplayNames();
            var displayName = matchedUser != null ? matchedUser.Username : memberId;
            SetStatus($"Đã xóa '{displayName}' khỏi nhóm '{grp.Name}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi xóa thành viên: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteCreateGrantAsync()
    {
        var subjectType = string.Equals(GrantSubjectType?.Trim(), "Group", StringComparison.OrdinalIgnoreCase)
            ? SubjectType.Group
            : SubjectType.User;

        var rawSubject = GrantSubjectId?.Trim();
        var subjectId = ResolveSubjectId(subjectType, rawSubject);
        if (string.IsNullOrWhiteSpace(subjectId))
        {
            SetStatus("Đối tượng nhận quyền không được để trống.", isError: true);
            return;
        }

        var isSystemRole = SelectedGrantRole?.Scope == RoleScope.System;
        var path = isSystemRole || string.IsNullOrWhiteSpace(GrantPath) ? null : GrantPath.Trim();

        var duplicate = Grants.FirstOrDefault(g =>
            g.SubjectType == subjectType
            && string.Equals(g.SubjectId, subjectId, StringComparison.Ordinal)
            && string.Equals(g.RoleId, GrantRoleId, StringComparison.Ordinal)
            && string.Equals(g.IsSystemScope ? "" : g.TargetPath, path ?? "", StringComparison.OrdinalIgnoreCase));
        if (duplicate != null)
        {
            SetStatus($"Quyền '{duplicate.RoleDisplay}' của '{duplicate.SubjectCleanName}' trên '{duplicate.TargetDisplay}' đã tồn tại.", isError: true);
            return;
        }

        IsCreateGrantDialogOpen = false;

        try
        {
            GrantInfo created;
            try
            {
                created = await _client.CreateGrantAsync(GrantRoleId, subjectType, subjectId, path);
            }
            catch (NotSupportedException)
            {
                created = new GrantInfo(
                    Id: $"grant-{Guid.NewGuid():N}"[..8],
                    RoleId: GrantRoleId,
                    SubjectType: subjectType,
                    SubjectId: subjectId,
                    Path: path,
                    ItemId: null);
            }

            var roleName = RoleEditorVm.Roles.FirstOrDefault(r => r.Id == created.RoleId)?.Name;
            var subjectDisplay = ResolveSubjectDisplayName(created.SubjectType, created.SubjectId);
            Grants.Insert(0, new UiGrantItem(created, roleName, subjectDisplay));
            NotifyListStates();
            SetStatus($"Đã cấp quyền '{roleName ?? GrantRoleId}' cho {subjectType} '{subjectDisplay}' trên '{path ?? "Hệ thống"}' thành công.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi cấp quyền: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteRevokeGrantAsync(UiGrantItem grant)
    {
        if (!grant.CanRevoke)
        {
            SetStatus("Không thể thu hồi quyền kế thừa từ thư mục cha.", isError: true);
            return;
        }

        try
        {
            try
            {
                await _client.RevokeGrantAsync(grant.Id);
            }
            catch (NotSupportedException) { }

            Grants.Remove(grant);
            NotifyListStates();
            SetStatus($"Đã thu hồi quyền '{grant.RoleDisplay}' của '{grant.SubjectDisplay}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi thu hồi quyền: {ex.Message}", isError: true);
        }
    }

    private void ClearRemainingFallbackData()
    {
        if (_usersAreFallback)
        {
            _usersAreFallback = false;
            Users.Clear();
        }
        if (_groupsAreFallback)
        {
            _groupsAreFallback = false;
            Groups.Clear();
            SelectedGroup = null;
        }
        if (_grantsAreFallback)
        {
            _grantsAreFallback = false;
            Grants.Clear();
        }
    }

    private void ResolveUserAndGroupDisplayNames()
    {
        var userNamesById = Users.ToDictionary(u => u.Id, u => u.Username, StringComparer.Ordinal);
        var groupNamesById = Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);

        foreach (var grp in Groups)
        {
            grp.SyncMemberItems(userNamesById);
        }

        foreach (var user in Users)
        {
            var resolvedNames = new List<string>();
            var seenGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var grp in Groups)
            {
                if (grp.Members.Contains(user.Id) || grp.Members.Contains(user.Username))
                {
                    if (seenGroupNames.Add(grp.Name))
                    {
                        resolvedNames.Add(grp.Name);
                    }
                }
            }

            foreach (var id in user.GroupIds)
            {
                var name = groupNamesById.TryGetValue(id, out var mapped) ? mapped : id;
                if (seenGroupNames.Add(name))
                {
                    resolvedNames.Add(name);
                }
            }

            if (resolvedNames.Count > 0)
            {
                user.GroupsText = string.Join(", ", resolvedNames);
            }
            else if (!_groupsAreFallback || !_usersAreFallback)
            {
                user.GroupsText = "Không có";
            }
        }
    }

    private void RebuildGrantsWithDisplayNames(IReadOnlyList<GrantInfo> rawGrants)
    {
        var roleNamesById = RoleEditorVm.Roles.ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);
        Grants.Clear();
        foreach (var g in rawGrants)
        {
            roleNamesById.TryGetValue(g.RoleId, out var roleName);
            var subjectDisplay = ResolveSubjectDisplayName(g.SubjectType, g.SubjectId);
            Grants.Add(new UiGrantItem(g, roleName, subjectDisplay));
        }
    }

    private string? ResolveSubjectId(SubjectType subjectType, string? rawSubject)
    {
        if (string.IsNullOrWhiteSpace(rawSubject)) return null;

        if (subjectType == SubjectType.User)
        {
            var matched = Users.FirstOrDefault(u => string.Equals(u.Id, rawSubject, StringComparison.Ordinal)
                || string.Equals(u.Username, rawSubject, StringComparison.OrdinalIgnoreCase));
            return matched?.Id ?? rawSubject;
        }

        var matchedGroup = Groups.FirstOrDefault(g => string.Equals(g.Id, rawSubject, StringComparison.Ordinal)
            || string.Equals(g.Name, rawSubject, StringComparison.OrdinalIgnoreCase));
        return matchedGroup?.Id ?? rawSubject;
    }

    private string ResolveSubjectDisplayName(SubjectType subjectType, string subjectId)
    {
        if (subjectType == SubjectType.User)
        {
            var user = Users.FirstOrDefault(u => string.Equals(u.Id, subjectId, StringComparison.Ordinal));
            return user != null ? $"{user.Username} ({user.Id})" : subjectId;
        }

        var group = Groups.FirstOrDefault(g => string.Equals(g.Id, subjectId, StringComparison.Ordinal));
        return group != null ? $"{group.Name} ({group.Id})" : subjectId;
    }

    private void RebuildCreateUserGroupOptions()
    {
        CreateUserGroupOptions.Clear();
        CreateUserGroupOptions.Add(new UiAdminOption("", "Không chọn nhóm"));
        foreach (var g in Groups)
        {
            CreateUserGroupOptions.Add(new UiAdminOption(g.Id, g.DisplayLabel));
        }
    }

    private void RebuildGrantSubjectOptions()
    {
        GrantSubjectOptions.Clear();
        var isGroup = string.Equals(GrantSubjectType?.Trim(), "Group", StringComparison.OrdinalIgnoreCase);
        if (isGroup)
        {
            foreach (var g in Groups)
            {
                GrantSubjectOptions.Add(new UiAdminOption(g.Id, g.DisplayLabel));
            }
        }
        else
        {
            foreach (var u in Users)
            {
                GrantSubjectOptions.Add(new UiAdminOption(u.Id, u.DisplayLabel));
            }
        }

        var nextSelection = GrantSubjectOptions.FirstOrDefault();
        SelectedGrantSubject = nextSelection;
        if (nextSelection is null)
        {
            GrantSubjectId = "";
        }
    }

    private void NotifyListStates()
    {
        OnPropertyChanged(nameof(FilteredUsers));
        OnPropertyChanged(nameof(FilteredGroups));
        OnPropertyChanged(nameof(IsUsersEmpty));
        OnPropertyChanged(nameof(IsGroupsEmpty));
        OnPropertyChanged(nameof(IsGrantsEmpty));
        OnPropertyChanged(nameof(FilteredGrants));
        OnPropertyChanged(nameof(IsFilteredGrantsEmpty));
        OnPropertyChanged(nameof(HasSelectedGroupGrants));
        OnPropertyChanged(nameof(SelectedGroupGrants));
        OnPropertyChanged(nameof(TotalUsersCount));
        OnPropertyChanged(nameof(ActiveUsersCount));
        OnPropertyChanged(nameof(DisabledUsersCount));
    }

    private void SetStatus(string msg, bool isError)
    {
        StatusMessage = msg;
        StatusIsError = isError;
    }

    private void LoadFallbackSamples()
    {
        Users.Clear();
        Users.Add(new UiUserItem("u-admin", "admin", false, "Admin, Team A"));
        Users.Add(new UiUserItem("u-an", "an.nguyen", false, "Team A"));
        Users.Add(new UiUserItem("u-tan", "tan.phan", false, "Team A"));
        Users.Add(new UiUserItem("u-guest", "guest_user", true, "Guests"));
        Users.Add(new UiUserItem("u-temp", "temp_tester", false, "Guests"));

        Groups.Clear();
        var teamA = new UiGroupItem("g-teama", "Team A", 3);
        teamA.Members.Add("an.nguyen");
        teamA.Members.Add("tan.phan");
        teamA.Members.Add("admin");
        Groups.Add(teamA);

        var guests = new UiGroupItem("g-guests", "Guests", 2);
        guests.Members.Add("guest_user");
        guests.Members.Add("temp_tester");
        Groups.Add(guests);

        var auditors = new UiGroupItem("g-auditors", "Auditors", 1);
        auditors.Members.Add("cuong.khong");
        Groups.Add(auditors);

        SelectedGroup = teamA;
        ResolveUserAndGroupDisplayNames();
        RebuildCreateUserGroupOptions();
        RebuildGrantSubjectOptions();

        Grants.Clear();
        Grants.Add(new UiGrantItem("grant-01", BuiltInRoles.Owner, "User: an.nguyen", "/projects", true, "Trực tiếp"));
        Grants.Add(new UiGrantItem("grant-02", BuiltInRoles.Editor, "Group: Team A", "/projects", true, "Trực tiếp"));
        Grants.Add(new UiGrantItem("grant-03", BuiltInRoles.Viewer, "Group: Guests", "/projects", true, "Trực tiếp"));
        Grants.Add(new UiGrantItem("grant-04", BuiltInRoles.Editor, "Group: Team A", "/projects/dfs", true, "Kế thừa từ /projects"));
    }
}
