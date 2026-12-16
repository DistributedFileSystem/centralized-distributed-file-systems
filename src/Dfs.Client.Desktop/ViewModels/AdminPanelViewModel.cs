using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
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
    private readonly string? _currentUserId;
    private bool _usersAreFallback = true;
    private bool _groupsAreFallback = true;
    private bool _grantsAreFallback = true;
    private int _loadGeneration;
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
    private bool _isQuotaDialogOpen;
    private UiUserItem? _selectedUserForQuota;
    private string _newQuotaGiBText = "5";
    private string _defaultQuotaGiBText = "5";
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

    public ObservableCollection<UiUserItem> Users { get; } = [];
    public ObservableCollection<UiGroupItem> Groups { get; } = [];
    public ObservableCollection<OrganizationInfo> Organizations { get; } = [];
    public Action? OrganizationsChanged { get; set; }

    // Organization IAM Console (per-Organization independent IAM)
    private OrganizationInfo? _selectedOrganization;
    private int _orgIamSubTabIndex;
    private int _orgIamLoadGeneration;
    private UiAdminOption? _selectedOrgMemberToAdd;
    private string _orgAddMemberMode = "Người dùng";
    private string _orgAddMemberSearchText = "";
    private bool _isOrgMemberDropDownOpen;
    private UiGroupItem? _selectedOrgGroupToAdd;
    private string _orgMemberSearchQuery = "";
    private string _orgGrantSubjectType = "Người dùng";
    private UiAdminOption? _selectedOrgGrantSubject;
    private string _orgGrantSubjectSearchText = "";
    private bool _isOrgSubjectDropDownOpen;
    private UiRoleItem? _selectedOrgGrantRole;
    private string _orgGrantRelativePath = "/";
    private bool _isOrgPathDropDownOpen;
    private string _orgGrantSearchQuery = "";
    private bool _isOrgIamLoading;

    public ObservableCollection<UiAdminOption> SelectedOrgMembers { get; } = [];
    public ObservableCollection<UiAdminOption> OrgAddMemberOptions { get; } = [];
    public ObservableCollection<string> OrgAddMemberNames { get; } = [];
    public ObservableCollection<UiGroupItem> OrgAddGroupOptions { get; } = [];
    public ObservableCollection<UiGrantItem> SelectedOrgGrants { get; } = [];
    public ObservableCollection<UiAdminOption> OrgGrantSubjectOptions { get; } = [];
    public ObservableCollection<string> OrgGrantSubjectNames { get; } = [];
    public ObservableCollection<UiRoleItem> OrgGrantRoleOptions { get; } = [];
    public ObservableCollection<string> OrgGrantPathOptions { get; } = [];
    public IReadOnlyList<string> OrgMemberAddModes { get; } = ["Người dùng", "Nhóm"];
    public IReadOnlyList<string> OrgGrantSubjectTypeLabels { get; } = ["Người dùng", "Nhóm"];

    public IEnumerable<UiAdminOption> FilteredOrgMembers => string.IsNullOrWhiteSpace(_orgMemberSearchQuery)
        ? SelectedOrgMembers
        : SelectedOrgMembers.Where(m => m.DisplayLabel.Contains(_orgMemberSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase));

    public IEnumerable<UiGrantItem> FilteredOrgGrants => string.IsNullOrWhiteSpace(_orgGrantSearchQuery)
        ? SelectedOrgGrants
        : SelectedOrgGrants.Where(g =>
            g.SubjectCleanName.Contains(_orgGrantSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase)
            || g.RoleDisplay.Contains(_orgGrantSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase)
            || g.TargetDisplay.Contains(_orgGrantSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase));

    public OrganizationInfo? SelectedOrganization
    {
        get => _selectedOrganization;
        set
        {
            if (SetProperty(ref _selectedOrganization, value))
            {
                OnPropertyChanged(nameof(HasSelectedOrganization));
                OnPropertyChanged(nameof(SelectedOrgMemberCountText));
                _ = LoadSelectedOrgIamAsync();
            }
        }
    }

    public bool HasSelectedOrganization => _selectedOrganization != null;

    private bool _isCurrentUserSelectedOrgAdmin;
    public bool IsCurrentUserSelectedOrgAdmin
    {
        get => _isCurrentUserSelectedOrgAdmin;
        private set
        {
            if (SetProperty(ref _isCurrentUserSelectedOrgAdmin, value))
            {
                OnPropertyChanged(nameof(IsCurrentUserSelectedOrgMemberOnly));
            }
        }
    }

    public bool IsCurrentUserSelectedOrgMemberOnly => !_isCurrentUserSelectedOrgAdmin;
    public string SelectedOrgMemberCountText => _selectedOrganization == null
        ? "0 thành viên"
        : $"{_selectedOrganization.MemberIds.Count} thành viên";

    public int OrgIamSubTabIndex
    {
        get => _orgIamSubTabIndex;
        set
        {
            if (SetProperty(ref _orgIamSubTabIndex, value))
            {
                OnPropertyChanged(nameof(IsOrgMembersSubTabSelected));
                OnPropertyChanged(nameof(IsOrgGrantsSubTabSelected));
                OnPropertyChanged(nameof(IsOrgRolesSubTabSelected));
                OnPropertyChanged(nameof(ActiveOrgRoleEditorVm));
            }
        }
    }

    public bool IsOrgMembersSubTabSelected => _orgIamSubTabIndex == 0;
    public bool IsOrgGrantsSubTabSelected => _orgIamSubTabIndex == 1;
    public bool IsOrgRolesSubTabSelected => _orgIamSubTabIndex == 2;
    public bool IsOrgMembersEmpty => SelectedOrgMembers.Count == 0;
    public bool IsOrgGrantsEmpty => SelectedOrgGrants.Count == 0;

    public bool IsOrgIamLoading
    {
        get => _isOrgIamLoading;
        set => SetProperty(ref _isOrgIamLoading, value);
    }

    public string OrgAddMemberMode
    {
        get => _orgAddMemberMode;
        set
        {
            if (SetProperty(ref _orgAddMemberMode, value))
            {
                OnPropertyChanged(nameof(IsOrgAddUserMode));
                OnPropertyChanged(nameof(IsOrgAddGroupMode));
            }
        }
    }

    public bool IsOrgAddUserMode => !string.Equals(_orgAddMemberMode, "Nhóm", StringComparison.OrdinalIgnoreCase);
    public bool IsOrgAddGroupMode => string.Equals(_orgAddMemberMode, "Nhóm", StringComparison.OrdinalIgnoreCase);

    public UiAdminOption? SelectedOrgMemberToAdd
    {
        get => _selectedOrgMemberToAdd;
        set => SetProperty(ref _selectedOrgMemberToAdd, value);
    }

    public string OrgAddMemberSearchText
    {
        get => _orgAddMemberSearchText;
        set => SetProperty(ref _orgAddMemberSearchText, value);
    }

    public bool IsOrgMemberDropDownOpen
    {
        get => _isOrgMemberDropDownOpen;
        set => SetProperty(ref _isOrgMemberDropDownOpen, value);
    }

    public UiGroupItem? SelectedOrgGroupToAdd
    {
        get => _selectedOrgGroupToAdd;
        set => SetProperty(ref _selectedOrgGroupToAdd, value);
    }

    public string OrgMemberSearchQuery
    {
        get => _orgMemberSearchQuery;
        set
        {
            if (SetProperty(ref _orgMemberSearchQuery, value))
            {
                OnPropertyChanged(nameof(FilteredOrgMembers));
            }
        }
    }

    public string OrgGrantSubjectType
    {
        get => _orgGrantSubjectType;
        set
        {
            if (SetProperty(ref _orgGrantSubjectType, value))
            {
                RebuildOrgGrantSubjectOptions();
            }
        }
    }

    public UiAdminOption? SelectedOrgGrantSubject
    {
        get => _selectedOrgGrantSubject;
        set
        {
            if (SetProperty(ref _selectedOrgGrantSubject, value))
                OrgGrantSubjectSearchText = value?.DisplayLabel ?? "";
        }
    }

    public string OrgGrantSubjectSearchText
    {
        get => _orgGrantSubjectSearchText;
        set => SetProperty(ref _orgGrantSubjectSearchText, value);
    }

    public bool IsOrgSubjectDropDownOpen
    {
        get => _isOrgSubjectDropDownOpen;
        set => SetProperty(ref _isOrgSubjectDropDownOpen, value);
    }

    public UiRoleItem? SelectedOrgGrantRole
    {
        get => _selectedOrgGrantRole;
        set => SetProperty(ref _selectedOrgGrantRole, value);
    }

    public string OrgGrantRelativePath
    {
        get => _orgGrantRelativePath;
        set => SetProperty(ref _orgGrantRelativePath, value);
    }

    public bool IsOrgPathDropDownOpen
    {
        get => _isOrgPathDropDownOpen;
        set => SetProperty(ref _isOrgPathDropDownOpen, value);
    }

    public string OrgGrantSearchQuery
    {
        get => _orgGrantSearchQuery;
        set
        {
            if (SetProperty(ref _orgGrantSearchQuery, value))
            {
                OnPropertyChanged(nameof(FilteredOrgGrants));
            }
        }
    }

    public ICommand SelectOrgIamSubTabCommand { get; }
    public ICommand RefreshSelectedOrgIamCommand { get; }
    public ICommand AddOrgMemberCommand { get; }
    public ICommand AddOrgGroupMembersCommand { get; }
    public ICommand RemoveOrgMemberCommand { get; }
    public ICommand GrantOrgAccessCommand { get; }
    public ICommand RevokeOrgGrantCommand { get; }
    public ICommand ToggleOrgMemberDropDownCommand { get; }
    public ICommand ToggleOrgSubjectDropDownCommand { get; }
    public ICommand ToggleOrgPathDropDownCommand { get; }
    private string _newOrgName = string.Empty;
    private string _newOrgSlug = string.Empty;
    private bool _newOrgSlugEdited;
    public string NewOrgName
    {
        get => _newOrgName;
        set
        {
            if (!SetProperty(ref _newOrgName, value)) return;
            if (string.IsNullOrEmpty(value)) _newOrgSlugEdited = false;
            if (!_newOrgSlugEdited)
            {
                _newOrgSlug = OrganizationSlug.Suggest(value, Organizations.Select(o => o.Slug));
                OnPropertyChanged(nameof(NewOrgSlug));
                OnPropertyChanged(nameof(NewOrgPathPreview));
            }
        }
    }
    public string NewOrgSlug
    {
        get => _newOrgSlug;
        set
        {
            if (SetProperty(ref _newOrgSlug, value))
            {
                _newOrgSlugEdited = true;
                OnPropertyChanged(nameof(NewOrgPathPreview));
            }
        }
    }
    public string NewOrgPathPreview => $"/orgs/{_newOrgSlug}";
    public ObservableCollection<UiGrantItem> Grants { get; } = [];
    public ObservableCollection<UiAdminOption> CreateUserGroupOptions { get; } = [];
    public ObservableCollection<UiAdminOption> GrantSubjectOptions { get; } = [];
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

    public IEnumerable<UiGroupItem> FilteredOrganizationGroups => FilteredGroups
        .Where(g => _selectedOrganization != null && g.OrganizationId == _selectedOrganization.Id);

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
                OnPropertyChanged(nameof(IsOrganizationsTabSelected));
                OnPropertyChanged(nameof(IsGrantsTabSelected));
                OnPropertyChanged(nameof(IsRolesTabSelected));
                OnPropertyChanged(nameof(ActiveSystemRoleEditorVm));
                OnPropertyChanged(nameof(ActiveOrgRoleEditorVm));
                OnPropertyChanged(nameof(CurrentSectionTitle));
                OnPropertyChanged(nameof(CurrentSectionDescription));
            }
        }
    }

    public string CurrentSectionTitle => _selectedTabIndex switch
    {
        1 => "Quản lý Nhóm",
        2 => "IAM · Phân quyền theo tài nguyên",
        3 => "IAM · Vai trò & Bộ quyền",
        4 => "Tổ chức & IAM",
        _ => "Quản lý Người dùng"
    };

    public string CurrentSectionDescription => _selectedTabIndex switch
    {
        1 => "Tạo nhóm làm việc và quản lý thành viên để phân quyền đồng loạt.",
        2 => "Cấp và thu hồi quyền truy cập chi tiết theo từng đường dẫn tài nguyên cho Người dùng hoặc Nhóm.",
        3 => "Thiết lập vai trò tùy chỉnh và chọn bộ quyền chi tiết cho phạm vi Hệ thống hoặc Tài nguyên.",
        4 => "Quản trị độc lập thành viên, phân quyền tài nguyên và vai trò tùy chỉnh cho từng tổ chức.",
        _ => "Tạo tài khoản mới, điều chỉnh hạn mức lưu trữ, đặt lại mật khẩu và quản lý trạng thái."
    };

    public bool IsUsersTabSelected => _selectedTabIndex == 0;
    public bool IsGroupsTabSelected => _selectedTabIndex == 1;
    public bool IsOrganizationsTabSelected => _selectedTabIndex == 4;
    public bool IsGrantsTabSelected => _selectedTabIndex == 2;
    public bool IsRolesTabSelected => _selectedTabIndex == 3;
    public RoleEditorViewModel? ActiveOrgRoleEditorVm => IsOrganizationsTabSelected && IsOrgRolesSubTabSelected ? RoleEditorVm : null;
    public RoleEditorViewModel? ActiveSystemRoleEditorVm => IsRolesTabSelected ? RoleEditorVm : null;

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

    public UiGroupItem? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                OnPropertyChanged(nameof(HasSelectedGroup));
            }
        }
    }

    public bool HasSelectedGroup => _selectedGroup != null;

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
                RebuildGrantSubjectOptions();
            }
        }
    }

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
            }
        }
    }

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
    public bool IsQuotaDialogOpen
    {
        get => _isQuotaDialogOpen;
        set => SetProperty(ref _isQuotaDialogOpen, value);
    }
    public UiUserItem? SelectedUserForQuota
    {
        get => _selectedUserForQuota;
        set => SetProperty(ref _selectedUserForQuota, value);
    }
    public string NewQuotaGiBText
    {
        get => _newQuotaGiBText;
        set => SetProperty(ref _newQuotaGiBText, value);
    }
    public string DefaultQuotaGiBText
    {
        get => _defaultQuotaGiBText;
        set => SetProperty(ref _defaultQuotaGiBText, value);
    }

    public ICommand CancelResetPasswordCommand { get; }
    public ICommand OpenQuotaDialogCommand { get; }
    public ICommand CancelQuotaDialogCommand { get; }
    public ICommand ConfirmUpdateQuotaCommand { get; }
    public ICommand UpdateDefaultQuotaCommand { get; }

    // Group Commands
    public ICommand OpenCreateGroupDialogCommand { get; }
    public ICommand ConfirmCreateGroupCommand { get; }
    public ICommand CreateOrganizationGroupCommand { get; }
    public ICommand CancelCreateGroupCommand { get; }
    public ICommand CreateOrganizationCommand { get; }
    public ICommand DeleteOrganizationCommand { get; }
    public ICommand ConfirmDeleteOrganizationCommand { get; }
    public ICommand CancelDeleteOrganizationCommand { get; }

    private bool _isDeleteOrgConfirmOpen;
    private OrganizationInfo? _pendingDeleteOrg;
    public bool IsDeleteOrgConfirmOpen
    {
        get => _isDeleteOrgConfirmOpen;
        set => SetProperty(ref _isDeleteOrgConfirmOpen, value);
    }
    public OrganizationInfo? PendingDeleteOrg
    {
        get => _pendingDeleteOrg;
        set
        {
            if (SetProperty(ref _pendingDeleteOrg, value))
            {
                OnPropertyChanged(nameof(PendingDeleteOrgDisplay));
            }
        }
    }
    public string PendingDeleteOrgDisplay => _pendingDeleteOrg is null
        ? ""
        : $"{_pendingDeleteOrg.Name} ({_pendingDeleteOrg.Slug})";

    public ICommand DeleteGroupCommand { get; }

    public ICommand OpenAddMemberDialogCommand { get; }
    public ICommand ConfirmAddMemberCommand { get; }
    public ICommand CancelAddMemberCommand { get; }
    public ICommand RemoveMemberCommand { get; }

    // Grant Commands
    public ICommand OpenCreateGrantDialogCommand { get; }
    public ICommand SetGrantFilterCommand { get; }
    public ICommand ConfirmCreateGrantCommand { get; }
    public ICommand CancelCreateGrantCommand { get; }
    public ICommand RevokeGrantCommand { get; }

    public AdminPanelViewModel(IDfsClient client, bool canManageRoles = true, string? currentUserId = null)
    {
        _client = client;
        _currentUserId = currentUserId;
        RoleEditorVm = new RoleEditorViewModel(_client, canManageRoles);

        RefreshCommand = new AsyncRelayCommand(async () => await LoadDataAsync());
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
        ConfirmCreateUserCommand = new AsyncRelayCommand(async () => await ExecuteCreateUserAsync());
        CancelCreateUserCommand = new RelayCommand(() => IsCreateUserDialogOpen = false);

        ToggleUserDisabledCommand = new AsyncRelayCommand(async param =>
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
        ConfirmResetPasswordCommand = new AsyncRelayCommand(async () => await ExecuteResetPasswordAsync());
        CancelResetPasswordCommand = new RelayCommand(() => IsResetPasswordDialogOpen = false);
        OpenQuotaDialogCommand = new RelayCommand(param =>
        {
            if (param is UiUserItem user)
            {
                SelectedUserForQuota = user;
                NewQuotaGiBText = "5";
                IsQuotaDialogOpen = true;
            }
        });
        CancelQuotaDialogCommand = new RelayCommand(() => IsQuotaDialogOpen = false);
        ConfirmUpdateQuotaCommand = new AsyncRelayCommand(async () =>
        {
            if (SelectedUserForQuota is null) return;
            if (!double.TryParse(NewQuotaGiBText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gib) || gib < 0)
            {
                SetStatus("Hạn mức GiB không hợp lệ, vui lòng nhập số từ 0 trở lên.", isError: true);
                return;
            }
            var bytes = (long)Math.Round(gib * 1024d * 1024d * 1024d);
            try
            {
                await _client.UpdateWorkspaceQuotaAsync(SelectedUserForQuota.Id, bytes);
                IsQuotaDialogOpen = false;
                var label = bytes == 0 ? "Không giới hạn" : $"{gib:0.##} GiB";
                SetStatus($"Đã cập nhật hạn mức lưu trữ cho '{SelectedUserForQuota.Username}' thành {label}.", isError: false);
            }
            catch (Exception ex)
            {
                SetStatus($"Lỗi cập nhật hạn mức: {ex.Message}", isError: true);
            }
        });
        UpdateDefaultQuotaCommand = new AsyncRelayCommand(async () =>
        {
            if (!double.TryParse(DefaultQuotaGiBText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gib) || gib < 0)
            {
                SetStatus("Hạn mức mặc định không hợp lệ, vui lòng nhập số từ 0 trở lên.", isError: true);
                return;
            }
            var bytes = (long)Math.Round(gib * 1024d * 1024d * 1024d);
            try
            {
                await _client.UpdateWorkspaceQuotaAsync("__default__", bytes);
                var label = bytes == 0 ? "Không giới hạn" : $"{gib:0.##} GiB";
                SetStatus($"Đã lưu hạn mức mặc định cho tài khoản mới: {label}.", isError: false);
            }
            catch (Exception ex)
            {
                SetStatus($"Lỗi lưu hạn mức mặc định: {ex.Message}", isError: true);
            }
        });

        // Group
        OpenCreateGroupDialogCommand = new RelayCommand(() =>
        {
            NewGroupName = "";
            IsCreateGroupDialogOpen = true;
        });
        ConfirmCreateGroupCommand = new AsyncRelayCommand(async () => await ExecuteCreateGroupAsync());
        CreateOrganizationGroupCommand = new AsyncRelayCommand(async () => await CreateSelectedOrganizationGroupAsync());
        CancelCreateGroupCommand = new RelayCommand(() => IsCreateGroupDialogOpen = false);
        CreateOrganizationCommand = new AsyncRelayCommand(async () => await ExecuteCreateOrganizationAsync());
        DeleteOrganizationCommand = new RelayCommand(param =>
        {
            if (param is OrganizationInfo org)
            {
                PendingDeleteOrg = org;
                IsDeleteOrgConfirmOpen = true;
            }
        });
        CancelDeleteOrganizationCommand = new RelayCommand(() =>
        {
            IsDeleteOrgConfirmOpen = false;
            PendingDeleteOrg = null;
        });
        ConfirmDeleteOrganizationCommand = new AsyncRelayCommand(async () =>
        {
            var target = PendingDeleteOrg;
            IsDeleteOrgConfirmOpen = false;
            PendingDeleteOrg = null;
            if (target is not null)
            {
                await ExecuteDeleteOrganizationAsync(target);
            }
        });

        SelectOrgIamSubTabCommand = new RelayCommand(param =>
        {
            if (param is string s && int.TryParse(s, out var idx))
            {
                OrgIamSubTabIndex = idx;
            }
            else if (param is int i)
            {
                OrgIamSubTabIndex = i;
            }
        });
        RefreshSelectedOrgIamCommand = new AsyncRelayCommand(async () => await LoadSelectedOrgIamAsync());
        AddOrgMemberCommand = new AsyncRelayCommand(async () => await ExecuteAddOrgMemberAsync());
        AddOrgGroupMembersCommand = new AsyncRelayCommand(async () => await ExecuteAddOrgGroupMembersAsync());
        ToggleOrgMemberDropDownCommand = new RelayCommand(() => IsOrgMemberDropDownOpen = !IsOrgMemberDropDownOpen);
        ToggleOrgSubjectDropDownCommand = new RelayCommand(() => IsOrgSubjectDropDownOpen = !IsOrgSubjectDropDownOpen);
        ToggleOrgPathDropDownCommand = new RelayCommand(() => IsOrgPathDropDownOpen = !IsOrgPathDropDownOpen);
        RemoveOrgMemberCommand = new AsyncRelayCommand(async param =>
        {
            if (param is UiAdminOption opt)
                await ExecuteRemoveOrgMemberAsync(opt.Id);
            else if (param is string id)
                await ExecuteRemoveOrgMemberAsync(id);
        });
        GrantOrgAccessCommand = new AsyncRelayCommand(async () => await ExecuteGrantOrgAccessAsync());
        RevokeOrgGrantCommand = new AsyncRelayCommand(async param =>
        {
            if (param is UiGrantItem grant)
                await ExecuteRevokeOrgGrantAsync(grant);
        });
        DeleteGroupCommand = new AsyncRelayCommand(async param =>
        {
            var target = param as UiGroupItem ?? SelectedGroup;
            if (target != null)
            {
                await ExecuteDeleteGroupAsync(target);
            }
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
        ConfirmAddMemberCommand = new AsyncRelayCommand(async () => await ExecuteAddMemberAsync());
        CancelAddMemberCommand = new RelayCommand(() => IsAddMemberDialogOpen = false);

        RemoveMemberCommand = new AsyncRelayCommand(async param =>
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
        OpenCreateGrantDialogCommand = new AsyncRelayCommand(async () => await OpenCreateGrantDialogAsync());
        SetGrantFilterCommand = new RelayCommand(param =>
        {
            if (param is string filter)
            {
                GrantFilter = filter;
            }
        });
        ConfirmCreateGrantCommand = new AsyncRelayCommand(async () => await ExecuteCreateGrantAsync());
        CancelCreateGrantCommand = new RelayCommand(() => IsCreateGrantDialogOpen = false);

        RevokeGrantCommand = new AsyncRelayCommand(async param =>
        {
            if (param is UiGrantItem grant) await ExecuteRevokeGrantAsync(grant);
        });

        if (IsDemoFakeClient(_client))
        {
            LoadFallbackSamples();
        }
    }

    private static bool IsDemoFakeClient(IDfsClient client) =>
        client.GetType().FullName?.StartsWith("Dfs.Fakes.", StringComparison.Ordinal) == true;

    private static bool IsFakeOrTestClient(IDfsClient client) =>
        IsDemoFakeClient(client) ||
        client.GetType().FullName?.StartsWith("Dfs.Tests.", StringComparison.Ordinal) == true;

    public async Task LoadDataAsync()
    {
        var gen = Interlocked.Increment(ref _loadGeneration);
        StatusMessage = "Đang đồng bộ dữ liệu quản trị từ Metadata Server...";
        StatusIsError = false;

        IReadOnlyList<UserInfo>? rawUsers = null;
        IReadOnlyList<GroupInfo>? rawGroups = null;
        IReadOnlyList<GrantInfo>? rawGrants = null;
        string? orgLoadError = null;

        try
        {
            rawUsers = await _client.ListUsersAsync();
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            _usersAreFallback = false;
            Users.Clear();
            foreach (var u in rawUsers) Users.Add(new UiUserItem(u));
        }
        catch (NotSupportedException) when (IsFakeOrTestClient(_client))
        {
            // Demo client fallback
        }
        catch (Dfs.Shared.Messages.DfsException ex) when (ex.Code is Dfs.Shared.Messages.ErrorCode.Forbidden or Dfs.Shared.Messages.ErrorCode.Unauthorized)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            // Regular users without user.manage still load their own Groups & Organizations
            _usersAreFallback = false;
            Users.Clear();
        }
        catch (Exception ex)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            ClearRemainingFallbackData();
            StatusMessage = $"Lỗi đồng bộ người dùng: {ex.Message}";
            StatusIsError = true;
            NotifyListStates();
            return;
        }

        try
        {
            rawGroups = await _client.ListGroupsAsync();
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            _groupsAreFallback = false;
            var prevGroupId = SelectedGroup?.Id;
            Groups.Clear();
            foreach (var g in rawGroups) Groups.Add(new UiGroupItem(g));
            SelectedGroup = Groups.FirstOrDefault(g => g.Id == prevGroupId) ?? Groups.FirstOrDefault();
            try
            {
                var prevOrgId = SelectedOrganization?.Id;
                var rawOrgs = await _client.ListOrganizationsAsync();
                if (gen != Volatile.Read(ref _loadGeneration)) return;
                Organizations.Clear();
                foreach (var o in rawOrgs) Organizations.Add(o);
                RoleEditorVm.EnableItemRoleManagement(Organizations.Count > 0);
                var matchedOrg = Organizations.FirstOrDefault(o => o.Id == prevOrgId) ?? Organizations.FirstOrDefault();
                _selectedOrganization = matchedOrg;
                OnPropertyChanged(nameof(SelectedOrganization));
                OnPropertyChanged(nameof(HasSelectedOrganization));
                OnPropertyChanged(nameof(SelectedOrgMemberCountText));
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }
            catch (Exception ex)
            {
                if (gen != Volatile.Read(ref _loadGeneration)) return;
                orgLoadError = $"Lỗi đồng bộ tổ chức: {ex.Message}";
            }
        }
        catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }
        catch (Exception ex)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            ClearRemainingFallbackData();
            StatusMessage = $"Lỗi đồng bộ nhóm: {ex.Message}";
            StatusIsError = true;
            NotifyListStates();
            return;
        }

        if (gen != Volatile.Read(ref _loadGeneration)) return;

        if (!RoleEditorVm.HasUnsavedChanges)
        {
            await RoleEditorVm.LoadRolesAsync();
            if (gen != Volatile.Read(ref _loadGeneration)) return;
        }

        try
        {
            rawGrants = await _client.ListGrantsAsync();
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            _grantsAreFallback = false;
            RebuildGrantsWithDisplayNames(rawGrants);
        }
        catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }
        catch (Dfs.Shared.Messages.DfsException ex) when (ex.Code is Dfs.Shared.Messages.ErrorCode.Forbidden or Dfs.Shared.Messages.ErrorCode.Unauthorized)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            // Regular users without role/grant permissions skip system grant listing
            _grantsAreFallback = false;
            Grants.Clear();
        }
        catch (Exception ex)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            ClearRemainingFallbackData();
            StatusMessage = $"Lỗi đồng bộ quyền: {ex.Message}";
            StatusIsError = true;
            NotifyListStates();
            return;
        }

        if (gen != Volatile.Read(ref _loadGeneration)) return;

        ResolveUserAndGroupDisplayNames();
        RebuildCreateUserGroupOptions();
        RebuildGrantSubjectOptions();
        NotifyListStates();
        await LoadSelectedOrgIamAsync();

        if (gen != Volatile.Read(ref _loadGeneration)) return;

        if (orgLoadError is not null)
        {
            SetStatus(orgLoadError, isError: true);
        }
        else
        {
            StatusMessage = !RoleEditorVm.HasUnsavedChanges
                ? "Đồng bộ dữ liệu Quản trị viên thành công."
                : "Đã đồng bộ Users/Groups/Grants (giữ nguyên thay đổi vai trò chưa lưu).";
            StatusIsError = false;
        }
    }

    private async Task OpenCreateGrantDialogAsync()
    {
        if (RoleEditorVm.Roles.Count == 0)
        {
            await RoleEditorVm.LoadRolesAsync();
        }

        await LoadGrantPathOptionsAsync();

        GrantSubjectType = "User";
        RebuildGrantSubjectOptions();
        SelectedGrantRole = RoleEditorVm.Roles.FirstOrDefault(r => r.Id == BuiltInRoles.EditorId)
            ?? RoleEditorVm.Roles.FirstOrDefault();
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

    private async Task ExecuteDeleteGroupAsync(UiGroupItem group)
    {
        try
        {
            try
            {
                await _client.DeleteGroupAsync(group.Id);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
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
                    catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }
                }
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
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
            IsCreateUserDialogOpen = false;
            NotifyListStates();
            SetStatus($"Đã tạo người dùng '{username}' thành công (Mật khẩu PBKDF2).", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi tạo người dùng: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteToggleDisableAsync(UiUserItem user)
    {
        var targetState = !user.Disabled;
        if (targetState && !string.IsNullOrEmpty(_currentUserId) && string.Equals(user.Id, _currentUserId, StringComparison.Ordinal))
        {
            SetStatus("Không thể tự khóa tài khoản đang đăng nhập.", isError: true);
            return;
        }
        try
        {
            try
            {
                await _client.SetUserDisabledAsync(user.Id, targetState);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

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
        if (string.IsNullOrWhiteSpace(newPass))
        {
            SetStatus("Mật khẩu mới không được để trống hoặc chỉ chứa khoảng trắng.", isError: true);
            return;
        }

        var user = SelectedUserForReset;

        try
        {
            try
            {
                await _client.ResetPasswordAsync(user.Id, newPass);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

            IsResetPasswordDialogOpen = false;
            SetStatus($"Đã đặt lại mật khẩu cho '{user.Username}' thành công.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi đổi mật khẩu: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteCreateGroupAsync()
        => await ExecuteCreateGroupAsync(null);

    public async Task CreateSelectedOrganizationGroupAsync()
        => await ExecuteCreateGroupAsync(_selectedOrganization?.Id ?? throw new InvalidOperationException("Chưa chọn tổ chức."));

    private async Task ExecuteCreateGroupAsync(string? organizationId)
    {
        var groupName = NewGroupName?.Trim();
        if (string.IsNullOrWhiteSpace(groupName))
        {
            SetStatus("Tên nhóm không được để trống.", isError: true);
            return;
        }

        try
        {
            GroupInfo created;
            try
            {
                created = organizationId is null ? await _client.CreateGroupAsync(groupName)
                    : await _client.CreateOrganizationGroupAsync(groupName, organizationId);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
            {
                created = new GroupInfo($"g-{Guid.NewGuid():N}"[..8], groupName, new ValueList<string>());
            }

            IsCreateGroupDialogOpen = false;
            Groups.Insert(0, new UiGroupItem(created));
            OnPropertyChanged(nameof(FilteredOrganizationGroups));
            if (organizationId != null) SelectedGroup = Groups[0];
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

        var grp = SelectedGroup;

        try
        {
            try
            {
                await _client.SetGroupMemberAsync(grp.Id, memberId, member: true);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

            IsAddMemberDialogOpen = false;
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
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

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

        try
        {
            GrantInfo created;
            try
            {
                created = await _client.CreateGrantAsync(GrantRoleId, subjectType, subjectId, path);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
            {
                created = new GrantInfo(
                    Id: $"grant-{Guid.NewGuid():N}"[..8],
                    RoleId: GrantRoleId,
                    SubjectType: subjectType,
                    SubjectId: subjectId,
                    Path: path,
                    ItemId: null);
            }

            IsCreateGrantDialogOpen = false;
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
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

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
                OnPropertyChanged(nameof(FilteredOrganizationGroups));
        OnPropertyChanged(nameof(IsUsersEmpty));
        OnPropertyChanged(nameof(IsGroupsEmpty));
        OnPropertyChanged(nameof(IsGrantsEmpty));
        OnPropertyChanged(nameof(FilteredGrants));
        OnPropertyChanged(nameof(IsFilteredGrantsEmpty));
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

    public async Task SelectOrganizationAsync(string orgId)
    {
        var match = Organizations.FirstOrDefault(o => string.Equals(o.Id, orgId, StringComparison.Ordinal));
        if (match != null)
        {
            _selectedOrganization = match;
            OnPropertyChanged(nameof(SelectedOrganization));
            OnPropertyChanged(nameof(HasSelectedOrganization));
            OnPropertyChanged(nameof(SelectedOrgMemberCountText));
            await LoadSelectedOrgIamAsync();
        }
    }

    private async Task ExecuteCreateOrganizationAsync()
    {
        var name = NewOrgName.Trim();
        var slug = NewOrgSlug.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(slug))
        {
            SetStatus("Vui lòng nhập đầy đủ Tên tổ chức và định danh.", isError: true);
            return;
        }
        try
        {
            var created = await _client.CreateOrganizationAsync(name, slug);
            Organizations.Insert(0, created);
            RoleEditorVm.EnableItemRoleManagement(true);
            SelectedOrganization = created;
            NewOrgName = string.Empty;
            NewOrgSlug = string.Empty;
            _newOrgSlugEdited = false;
            SetStatus($"Đã tạo tổ chức '{created.Name}' thành công.", isError: false);
            OrganizationsChanged?.Invoke();
        }
        catch (Dfs.Shared.Messages.DfsException ex) when (ex.Code == Dfs.Shared.Messages.ErrorCode.AlreadyExists)
        {
            _newOrgSlug = OrganizationSlug.Suggest(slug, Organizations.Select(o => o.Slug).Append(slug));
            _newOrgSlugEdited = true;
            OnPropertyChanged(nameof(NewOrgSlug));
            OnPropertyChanged(nameof(NewOrgPathPreview));
            SetStatus("Định danh đã tồn tại. Vui lòng kiểm tra định danh gợi ý và tạo lại.", isError: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Không thể tạo tổ chức: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteDeleteOrganizationAsync(OrganizationInfo org)
    {
        try
        {
            await _client.DeleteOrganizationAsync(org.Id);
            Organizations.Remove(org);
            if (SelectedOrganization?.Id == org.Id)
            {
                SelectedOrganization = Organizations.FirstOrDefault();
            }
            SetStatus($"Đã xóa tổ chức '{org.Name}'.", isError: false);
            OrganizationsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus($"Không thể xóa tổ chức: {ex.Message}", isError: true);
        }
    }

    private static bool IsGroupSubjectType(string? label) =>
        string.Equals(label, "Group", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "Nhóm", StringComparison.OrdinalIgnoreCase);

    private void RebuildOrgGrantSubjectOptions()
    {
        OrgGrantSubjectOptions.Clear();
        OrgGrantSubjectNames.Clear();
        if (IsGroupSubjectType(OrgGrantSubjectType))
        {
            foreach (var g in Groups.Where(g => g.OrganizationId == _selectedOrganization?.Id && g.OrganizationId != null))
            {
                OrgGrantSubjectOptions.Add(new UiAdminOption(g.Id, g.Name));
                OrgGrantSubjectNames.Add(g.Name);
            }
        }
        else
        {
            foreach (var m in SelectedOrgMembers)
            {
                OrgGrantSubjectOptions.Add(new UiAdminOption(m.Id, m.DisplayLabel));
                OrgGrantSubjectNames.Add(m.DisplayLabel);
            }
        }
        SelectedOrgGrantSubject = OrgGrantSubjectOptions.FirstOrDefault();
        OrgGrantSubjectSearchText = SelectedOrgGrantSubject?.DisplayLabel ?? "";
    }

    private void RebuildOrgGrantRoleOptions()
    {
        var prevId = SelectedOrgGrantRole?.Id;
        OrgGrantRoleOptions.Clear();
        foreach (var r in RoleEditorVm.Roles.Where(r => r.Scope == RoleScope.Item))
        {
            OrgGrantRoleOptions.Add(r);
        }
        SelectedOrgGrantRole = OrgGrantRoleOptions.FirstOrDefault(r => r.Id == prevId)
            ?? OrgGrantRoleOptions.FirstOrDefault(r => r.Id == BuiltInRoles.EditorId)
            ?? OrgGrantRoleOptions.FirstOrDefault();
    }

    private static string AbstractOrgGrantPath(string? fullPath, string orgRootPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return "/";
        var root = orgRootPath.TrimEnd('/');
        if (string.Equals(fullPath, root, StringComparison.Ordinal)) return "/";
        if (fullPath.StartsWith(root + "/", StringComparison.Ordinal))
        {
            return fullPath[root.Length..];
        }
        return fullPath;
    }

    private static string ResolveFallbackRoleName(string roleId) => roleId switch
    {
        "r-org-admin" => "OrgAdmin",
        "r-org-member" => "OrgMember",
        "r-owner" => "Owner",
        "r-editor" => "Editor",
        "r-viewer" => "Viewer",
        "r-admin" => "Admin",
        _ => roleId
    };

    private async Task<List<string>> DiscoverOrgPathsAsync(string orgRootPath)
    {
        var results = new List<string> { "/" };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { orgRootPath };
        var queue = new Queue<(string FullPath, int Depth)>();
        queue.Enqueue((orgRootPath, 0));

        const int maxDepth = 3;
        const int maxItems = 120;

        try
        {
            while (queue.Count > 0 && results.Count < maxItems)
            {
                var (dir, depth) = queue.Dequeue();
                IReadOnlyList<ItemInfo> children;
                try
                {
                    children = await _client.ListDirAsync(dir);
                }
                catch
                {
                    continue;
                }

                foreach (var child in children.OrderByDescending(c => c.Kind == ItemKind.Folder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (results.Count >= maxItems) break;
                    var rel = AbstractOrgGrantPath(child.Path, orgRootPath);
                    if (!results.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    {
                        results.Add(rel);
                    }
                    if (child.Kind == ItemKind.Folder && depth < maxDepth && visited.Add(child.Path))
                    {
                        queue.Enqueue((child.Path, depth + 1));
                    }
                }
            }
        }
        catch { }

        return results;
    }

    private async Task LoadSelectedOrgIamAsync()
    {
        var gen = ++_orgIamLoadGeneration;
        var org = _selectedOrganization;
        if (org == null)
        {
            IsCurrentUserSelectedOrgAdmin = false;
            SelectedOrgMembers.Clear();
            OrgAddMemberOptions.Clear();
            OrgAddMemberNames.Clear();
            OrgAddGroupOptions.Clear();
            SelectedOrgGrants.Clear();
            OrgGrantPathOptions.Clear();
            OnPropertyChanged(nameof(FilteredOrgMembers));
            OnPropertyChanged(nameof(FilteredOrgGrants));
            OnPropertyChanged(nameof(IsOrgMembersEmpty));
            OnPropertyChanged(nameof(IsOrgGrantsEmpty));
            return;
        }

        IsOrgIamLoading = true;
        try
        {
            var latestOrganizations = await _client.ListOrganizationsAsync();
            if (gen != _orgIamLoadGeneration) return;
            var latestOrg = latestOrganizations.FirstOrDefault(o => o.Id == org.Id);
            if (latestOrg is null) return;
            org = latestOrg;
            _selectedOrganization = org;
            OnPropertyChanged(nameof(SelectedOrganization));
            if (RoleEditorVm.Roles.Count == 0 && !RoleEditorVm.HasUnsavedChanges)
            {
                await RoleEditorVm.LoadRolesAsync();
            }

            IReadOnlyList<GrantInfo> rawOrgGrants = [];
            var canManageSelectedOrg = false;
            try
            {
                rawOrgGrants = await _client.ListGrantsAsync(path: org.RootPath);
                canManageSelectedOrg = true;
            }
            catch (Dfs.Shared.Messages.DfsException ex) when (ex.Code is Dfs.Shared.Messages.ErrorCode.Forbidden or Dfs.Shared.Messages.ErrorCode.Unauthorized)
            {
                canManageSelectedOrg = false;
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
            {
                canManageSelectedOrg = true;
            }

            IReadOnlyList<string> discoveredPaths = canManageSelectedOrg
                ? await DiscoverOrgPathsAsync(org.RootPath)
                : ["/"];

            var freshGroups = await _client.ListGroupsAsync();
            var freshUsers = await _client.ListUsersAsync();

            // Drop stale async result if a newer load started while we awaited
            if (gen != _orgIamLoadGeneration) return;

            Groups.Clear();
            foreach (var group in freshGroups) Groups.Add(new UiGroupItem(group));
            Users.Clear();
            foreach (var user in freshUsers) Users.Add(new UiUserItem(user));
            ResolveUserAndGroupDisplayNames();

            IsCurrentUserSelectedOrgAdmin = canManageSelectedOrg;

            SelectedOrgMembers.Clear();
            OrgAddMemberOptions.Clear();
            OrgAddMemberNames.Clear();
            OrgAddGroupOptions.Clear();
            SelectedOrgGrants.Clear();
            OrgGrantPathOptions.Clear();

            var memberIdSet = new HashSet<string>(org.MemberIds, StringComparer.Ordinal);
            foreach (var memberId in org.MemberIds)
            {
                var matched = Users.FirstOrDefault(u => string.Equals(u.Id, memberId, StringComparison.Ordinal));
                SelectedOrgMembers.Add(new UiAdminOption(memberId, matched?.Username ?? memberId));
            }

            foreach (var u in Users.Where(u => !u.Disabled && !memberIdSet.Contains(u.Id)))
            {
                OrgAddMemberOptions.Add(new UiAdminOption(u.Id, u.Username));
                OrgAddMemberNames.Add(u.Username);
            }
            SelectedOrgMemberToAdd = OrgAddMemberOptions.FirstOrDefault();
            OrgAddMemberSearchText = "";

            foreach (var g in Groups.Where(g => g.OrganizationId == org.Id))
            {
                OrgAddGroupOptions.Add(g);
            }
            OnPropertyChanged(nameof(FilteredOrganizationGroups));
            SelectedGroup = FilteredOrganizationGroups.FirstOrDefault();
            SelectedOrgGroupToAdd = OrgAddGroupOptions.FirstOrDefault();

            foreach (var p in discoveredPaths)
            {
                OrgGrantPathOptions.Add(p);
            }
            if (string.IsNullOrWhiteSpace(OrgGrantRelativePath))
            {
                OrgGrantRelativePath = "/";
            }

            RebuildOrgGrantSubjectOptions();
            RebuildOrgGrantRoleOptions();

            var roleNamesById = RoleEditorVm.Roles.ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);
            var seenGrantIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in rawOrgGrants)
            {
                if (!seenGrantIds.Add(g.Id)) continue;
                var roleDisplay = roleNamesById.TryGetValue(g.RoleId, out var rn) ? rn : ResolveFallbackRoleName(g.RoleId);
                var subjectDisplay = ResolveSubjectDisplayName(g.SubjectType, g.SubjectId);
                var abstractedPath = AbstractOrgGrantPath(g.Path, org.RootPath);
                SelectedOrgGrants.Add(new UiGrantItem(g.Id, roleDisplay, subjectDisplay, abstractedPath, true, "Trực tiếp")
                {
                    IsProtected = g.SubjectType == SubjectType.User && g.Path == org.RootPath &&
                        g.Id == $"g-org-admin-{org.Id}-{g.SubjectId}"
                });
            }
        }
        catch (Exception ex)
        {
            if (gen == _orgIamLoadGeneration)
            {
                IsCurrentUserSelectedOrgAdmin = false;
                SelectedOrgMembers.Clear();
                SelectedOrgGrants.Clear();
                SetStatus($"Lỗi đồng bộ IAM tổ chức: {ex.Message}", isError: true);
            }
        }
        finally
        {
            if (gen == _orgIamLoadGeneration)
            {
                IsOrgIamLoading = false;
                OnPropertyChanged(nameof(SelectedOrgMemberCountText));
                OnPropertyChanged(nameof(FilteredOrgMembers));
                OnPropertyChanged(nameof(FilteredOrgGrants));
                OnPropertyChanged(nameof(IsOrgMembersEmpty));
                OnPropertyChanged(nameof(IsOrgGrantsEmpty));
            }
        }
    }

    private async Task ExecuteAddOrgMemberAsync()
    {
        var org = _selectedOrganization;
        if (org == null) return;

        UiAdminOption? candidate = null;
        var typed = OrgAddMemberSearchText.Trim();
        if (!string.IsNullOrWhiteSpace(typed))
        {
            candidate = OrgAddMemberOptions.FirstOrDefault(u =>
                string.Equals(u.DisplayLabel, typed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(u.Id, typed, StringComparison.OrdinalIgnoreCase));
        }
        candidate ??= SelectedOrgMemberToAdd;

        if (candidate == null)
        {
            SetStatus("Vui lòng tìm và chọn người dùng hợp lệ để thêm vào tổ chức.", isError: true);
            return;
        }

        try
        {
            await _client.SetOrganizationMemberAsync(org.Id, candidate.Id, true);
            OrgAddMemberSearchText = "";
            await ReloadOrganizationsAndKeepSelectionAsync(org.Id);
            SetStatus($"Đã thêm '{candidate.DisplayLabel}' vào tổ chức '{org.Name}'.", isError: false);
            OrganizationsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus($"Không thể thêm thành viên: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteAddOrgGroupMembersAsync()
    {
        var org = _selectedOrganization;
        var group = SelectedOrgGroupToAdd;
        if (org == null || group == null)
        {
            SetStatus("Vui lòng chọn nhóm cần thêm vào tổ chức.", isError: true);
            return;
        }

        var existing = new HashSet<string>(org.MemberIds, StringComparer.Ordinal);
        var toAdd = new List<string>();
        foreach (var rawMember in group.Members)
        {
            var resolvedId = ResolveSubjectId(SubjectType.User, rawMember);
            if (!string.IsNullOrWhiteSpace(resolvedId) && !existing.Contains(resolvedId) && !toAdd.Contains(resolvedId, StringComparer.Ordinal))
            {
                toAdd.Add(resolvedId);
            }
        }

        if (toAdd.Count == 0)
        {
            SetStatus($"Tất cả thành viên trong nhóm '{group.Name}' đã có mặt trong tổ chức hoặc nhóm đang trống.", isError: false);
            return;
        }

        var added = 0;
        try
        {
            foreach (var uid in toAdd)
            {
                await _client.SetOrganizationMemberAsync(org.Id, uid, true);
                added++;
            }
            await ReloadOrganizationsAndKeepSelectionAsync(org.Id);
            SetStatus($"Đã thêm {added} thành viên từ nhóm '{group.Name}' vào tổ chức '{org.Name}'.", isError: false);
            OrganizationsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (added > 0)
            {
                await ReloadOrganizationsAndKeepSelectionAsync(org.Id);
                OrganizationsChanged?.Invoke();
            }
            SetStatus($"Đã thêm {added}/{toAdd.Count} thành viên từ nhóm '{group.Name}'. Lỗi: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteRemoveOrgMemberAsync(string userId)
    {
        var org = _selectedOrganization;
        if (org == null || string.IsNullOrWhiteSpace(userId)) return;

        try
        {
            await _client.SetOrganizationMemberAsync(org.Id, userId, false);
            await ReloadOrganizationsAndKeepSelectionAsync(org.Id);
            SetStatus($"Đã gỡ thành viên khỏi tổ chức '{org.Name}'.", isError: false);
            OrganizationsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus($"Không thể gỡ thành viên: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteGrantOrgAccessAsync()
    {
        var org = _selectedOrganization;
        if (org == null) return;

        var subject = SelectedOrgGrantSubject;

        if (subject == null || SelectedOrgGrantRole == null)
        {
            SetStatus("Vui lòng chọn đối tượng nhận quyền và vai trò.", isError: true);
            return;
        }

        var rel = string.IsNullOrWhiteSpace(OrgGrantRelativePath) ? "/" : OrgGrantRelativePath.Trim();
        var trimmed = rel.Trim('/');
        var fullPath = string.IsNullOrEmpty(trimmed) ? org.RootPath : $"{org.RootPath.TrimEnd('/')}/{trimmed}";
        var subjectType = IsGroupSubjectType(OrgGrantSubjectType) ? SubjectType.Group : SubjectType.User;

        try
        {
            await _client.CreateGrantAsync(SelectedOrgGrantRole.Id, subjectType, subject.Id, fullPath);
            OrgGrantRelativePath = "/";
            await LoadSelectedOrgIamAsync();
            SetStatus($"Đã cấp vai trò '{SelectedOrgGrantRole.Name}' cho '{subject.DisplayLabel}' tại {(string.IsNullOrEmpty(trimmed) ? "/" : "/" + trimmed)}.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Không thể cấp quyền trong tổ chức: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteRevokeOrgGrantAsync(UiGrantItem grant)
    {
        if (!grant.CanRevoke) return;
        try
        {
            await _client.RevokeGrantAsync(grant.Id);
            await LoadSelectedOrgIamAsync();
            SetStatus($"Đã thu hồi quyền của '{grant.SubjectDisplay}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Không thể thu hồi quyền: {ex.Message}", isError: true);
        }
    }

    private async Task ReloadOrganizationsAndKeepSelectionAsync(string orgId)
    {
        var rawOrgs = await _client.ListOrganizationsAsync();
        Organizations.Clear();
        foreach (var o in rawOrgs) Organizations.Add(o);
        var matched = Organizations.FirstOrDefault(o => string.Equals(o.Id, orgId, StringComparison.Ordinal))
            ?? Organizations.FirstOrDefault();
        _selectedOrganization = matched;
        OnPropertyChanged(nameof(SelectedOrganization));
        OnPropertyChanged(nameof(HasSelectedOrganization));
        OnPropertyChanged(nameof(SelectedOrgMemberCountText));
        await LoadSelectedOrgIamAsync();
    }
}
