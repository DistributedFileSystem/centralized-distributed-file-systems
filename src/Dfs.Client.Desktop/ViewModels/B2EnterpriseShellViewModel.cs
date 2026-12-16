using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class B2EnterpriseShellViewModel : ViewModelBase, IDisposable
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private readonly Action _onSwitchToClassicUi;
    private readonly SemaphoreSlim _metricsRefreshGate = new(1, 1);
    private bool _disposed;
    private bool _userNavigated;
    private bool _workspaceRootInitialized;

    private string _activeSection = "files";
    private string _sectionTitle = "Tổ chức";
    private string _sectionSubtitle = "Enterprise distributed storage explorer (Personal Workspace & Organization roots)";
    private string _quotaSummary = "Đang tải...";
    private double _quotaPercent;
    private string _clusterSummary = "Đang kiểm tra...";
    private string _clusterHealthColor = "#059669";
    private string _orgCountSummary = "0 Tổ chức";
    private string _personalWorkspacePath;

    public UserRef CurrentUser { get; }
    public string RoleBadgeText { get; }
    public string EndpointDisplay { get; }
    public bool HasAdminPanelAccess { get; }
    public bool CanViewCluster { get; }
    public bool CanViewAudit { get; }
    public bool HasInfrastructureAccess => CanViewCluster || CanViewAudit;
    public bool IsSystemAdmin { get; }
    public bool IsRegularUser => !IsSystemAdmin;
    public string UserInitial => string.IsNullOrWhiteSpace(CurrentUser.Username)
        ? "U"
        : CurrentUser.Username[0].ToString().ToUpperInvariant();

    public FileBrowserViewModel FileBrowserVm { get; }
    public TransferManagerViewModel TransferManagerVm { get; }
    public AdminPanelViewModel? AdminPanelVm { get; }
    public ClusterStatusViewModel? ClusterStatusVm { get; }
    public RepairProgressViewModel? RepairProgressVm { get; }
    public AuditLogViewModel? AuditLogVm { get; }

    public ObservableCollection<OrganizationInfo> QuickOrganizations { get; } = [];

    public string ActiveSection
    {
        get => _activeSection;
        private set
        {
            if (SetProperty(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(IsFilesActive));
                OnPropertyChanged(nameof(IsSharedActive));
                OnPropertyChanged(nameof(IsTransfersActive));
                OnPropertyChanged(nameof(IsAdminSectionActive));
                OnPropertyChanged(nameof(IsOrgsActive));
                OnPropertyChanged(nameof(IsUsersActive));
                OnPropertyChanged(nameof(IsGroupsActive));
                OnPropertyChanged(nameof(IsGrantsActive));
                OnPropertyChanged(nameof(IsRolesActive));
                OnPropertyChanged(nameof(IsClusterActive));
                OnPropertyChanged(nameof(IsRepairActive));
                OnPropertyChanged(nameof(ActiveOrgSpaceRoleEditorVm));
                OnPropertyChanged(nameof(IsAuditActive));
                OnPropertyChanged(nameof(IsOrgSpaceActive));
                OnPropertyChanged(nameof(ActiveOrgSpaceRoleEditorVm));
                OnPropertyChanged(nameof(IsOrgSpaceIamPanelVisible));
                OnPropertyChanged(nameof(ShowBucketsOverview));
                OnPropertyChanged(nameof(ShowFileBrowser));
                OnPropertyChanged(nameof(ShowKpiStrip));
                OnPropertyChanged(nameof(IsWorkspacesTabActive));
                OnPropertyChanged(nameof(IsExplorerTabActive));
                OnPropertyChanged(nameof(WorkspacesNavBg));
                OnPropertyChanged(nameof(ExplorerNavBg));
                OnPropertyChanged(nameof(WorkspacesTabBg));
                OnPropertyChanged(nameof(WorkspacesTabFg));
                OnPropertyChanged(nameof(ExplorerTabBg));
                OnPropertyChanged(nameof(ExplorerTabFg));
                OnPropertyChanged(nameof(FilesNavBg));
                OnPropertyChanged(nameof(SharedNavBg));
                OnPropertyChanged(nameof(TransfersNavBg));
                OnPropertyChanged(nameof(OrgsNavBg));
                OnPropertyChanged(nameof(UsersNavBg));
                OnPropertyChanged(nameof(GroupsNavBg));
                OnPropertyChanged(nameof(GrantsNavBg));
                OnPropertyChanged(nameof(RolesNavBg));
                OnPropertyChanged(nameof(IsAccessControlActive));
                OnPropertyChanged(nameof(AccessControlNavBg));
                OnPropertyChanged(nameof(IsWorkspacesTabActive));
                OnPropertyChanged(nameof(IsExplorerTabActive));
                OnPropertyChanged(nameof(WorkspacesNavBg));
                OnPropertyChanged(nameof(ExplorerNavBg));
                OnPropertyChanged(nameof(WorkspacesTabBg));
                OnPropertyChanged(nameof(WorkspacesTabFg));
                OnPropertyChanged(nameof(ExplorerTabBg));
                OnPropertyChanged(nameof(ExplorerTabFg));
                OnPropertyChanged(nameof(RolesSubTabBg));
                OnPropertyChanged(nameof(RolesSubTabFg));
                OnPropertyChanged(nameof(GrantsSubTabBg));
                OnPropertyChanged(nameof(GrantsSubTabFg));
                OnPropertyChanged(nameof(ClusterNavBg));
                OnPropertyChanged(nameof(RepairNavBg));
                OnPropertyChanged(nameof(AuditNavBg));
            }
        }
    }

    public bool IsFilesActive => _activeSection == "files";
    public bool IsSharedActive => _activeSection == "shared";
    private bool _isBucketsOverviewVisible = true;
    public bool IsBucketsOverviewVisible
    {
        get => _isBucketsOverviewVisible;
        set
        {
            if (SetProperty(ref _isBucketsOverviewVisible, value))
            {
                OnPropertyChanged(nameof(ShowBucketsOverview));
                OnPropertyChanged(nameof(ShowFileBrowser));
                OnPropertyChanged(nameof(ShowKpiStrip));
                OnPropertyChanged(nameof(IsWorkspacesTabActive));
                OnPropertyChanged(nameof(IsExplorerTabActive));
                OnPropertyChanged(nameof(WorkspacesNavBg));
                OnPropertyChanged(nameof(ExplorerNavBg));
                OnPropertyChanged(nameof(WorkspacesTabBg));
                OnPropertyChanged(nameof(WorkspacesTabFg));
                OnPropertyChanged(nameof(ExplorerTabBg));
                OnPropertyChanged(nameof(ExplorerTabFg));
            }
        }
    }

    private OrganizationInfo? _activeOrganization;
    private int _orgSpaceTabIndex;

    public OrganizationInfo? ActiveOrganization
    {
        get => _activeOrganization;
        private set
        {
            if (SetProperty(ref _activeOrganization, value))
            {
                OnPropertyChanged(nameof(IsOrgSpaceActive));
                OnPropertyChanged(nameof(ActiveOrgSpaceRoleEditorVm));
                OnPropertyChanged(nameof(IsOrgSpaceIamPanelVisible));
                OnPropertyChanged(nameof(ShowFileBrowser));
                OnPropertyChanged(nameof(IsWorkspacesTabActive));
                OnPropertyChanged(nameof(WorkspacesNavBg));
                OnPropertyChanged(nameof(ActiveOrgMemberCountText));
            }
        }
    }

    public int OrgSpaceTabIndex
    {
        get => _orgSpaceTabIndex;
        set
        {
            if (SetProperty(ref _orgSpaceTabIndex, value))
            {
                OnPropertyChanged(nameof(IsOrgSpaceFilesTab));
                OnPropertyChanged(nameof(IsOrgSpaceMembersTab));
                OnPropertyChanged(nameof(IsOrgSpaceGroupsTab));
                OnPropertyChanged(nameof(IsOrgSpaceGrantsTab));
                OnPropertyChanged(nameof(IsOrgSpaceRolesTab));
                OnPropertyChanged(nameof(ActiveOrgSpaceRoleEditorVm));
                OnPropertyChanged(nameof(IsOrgSpaceIamPanelVisible));
                OnPropertyChanged(nameof(ShowFileBrowser));
                OnPropertyChanged(nameof(OrgFilesTabBg));
                OnPropertyChanged(nameof(OrgFilesTabFg));
                OnPropertyChanged(nameof(OrgMembersTabBg));
                OnPropertyChanged(nameof(OrgMembersTabFg));
                OnPropertyChanged(nameof(OrgGroupsTabBg));
                OnPropertyChanged(nameof(OrgGroupsTabFg));
                OnPropertyChanged(nameof(OrgGrantsTabBg));
                OnPropertyChanged(nameof(OrgGrantsTabFg));
                OnPropertyChanged(nameof(OrgRolesTabBg));
                OnPropertyChanged(nameof(OrgRolesTabFg));
            }
        }
    }

    public bool IsOrgSpaceActive => _activeSection == "org-space" && _activeOrganization != null;
    public bool IsOrgSpaceFilesTab => _orgSpaceTabIndex == 0;
    public bool IsOrgSpaceMembersTab => _orgSpaceTabIndex == 1;
    public bool IsOrgSpaceGroupsTab => _orgSpaceTabIndex == 2;
    public bool IsOrgSpaceGrantsTab => _orgSpaceTabIndex == 3;
    public bool IsOrgSpaceRolesTab => _orgSpaceTabIndex == 4;
    public bool IsOrgSpaceIamPanelVisible => IsOrgSpaceActive && !IsOrgSpaceFilesTab;
    public string ActiveOrgMemberCountText => _activeOrganization == null ? "" : $"{_activeOrganization.MemberIds.Count} thành viên";

    public string OrgFilesTabBg => IsOrgSpaceFilesTab ? "#EFF6FF" : "Transparent";
    public string OrgFilesTabFg => IsOrgSpaceFilesTab ? "#1D4ED8" : "#475569";
    public string OrgMembersTabBg => IsOrgSpaceMembersTab ? "#EFF6FF" : "Transparent";
    public string OrgMembersTabFg => IsOrgSpaceMembersTab ? "#1D4ED8" : "#475569";
    public string OrgGroupsTabBg => IsOrgSpaceGroupsTab ? "#EFF6FF" : "Transparent";
    public string OrgGroupsTabFg => IsOrgSpaceGroupsTab ? "#1D4ED8" : "#475569";
    public string OrgGrantsTabBg => IsOrgSpaceGrantsTab ? "#EFF6FF" : "Transparent";
    public string OrgGrantsTabFg => IsOrgSpaceGrantsTab ? "#1D4ED8" : "#475569";
    public string OrgRolesTabBg => IsOrgSpaceRolesTab ? "#EFF6FF" : "Transparent";
    public string OrgRolesTabFg => IsOrgSpaceRolesTab ? "#1D4ED8" : "#475569";

    public bool ShowBucketsOverview => IsFilesActive && _isBucketsOverviewVisible;
    public bool ShowFileBrowser => (IsFilesActive && !_isBucketsOverviewVisible) || IsSharedActive || (IsOrgSpaceActive && IsOrgSpaceFilesTab);
    public bool ShowKpiStrip => IsFilesActive && _isBucketsOverviewVisible;
    public bool CanManageOrgs => AdminPanelVm is not null;
    private bool _isQuickCreateOrgDialogOpen;
    private string _quickOrgName = "";
    private string _quickOrgSlug = "";
    private bool _quickOrgSlugEdited;
    private string _quickOrgError = "";
    public bool IsQuickCreateOrgDialogOpen
    {
        get => _isQuickCreateOrgDialogOpen;
        set => SetProperty(ref _isQuickCreateOrgDialogOpen, value);
    }
    public string QuickOrgName
    {
        get => _quickOrgName;
        set
        {
            if (SetProperty(ref _quickOrgName, value) && !_quickOrgSlugEdited)
            {
                _quickOrgSlug = OrganizationSlug.Suggest(value, QuickOrganizations.Select(o => o.Slug));
                OnPropertyChanged(nameof(QuickOrgSlug));
                OnPropertyChanged(nameof(QuickOrgPathPreview));
            }
        }
    }
    public string QuickOrgSlug
    {
        get => _quickOrgSlug;
        set
        {
            if (SetProperty(ref _quickOrgSlug, value))
            {
                _quickOrgSlugEdited = true;
                OnPropertyChanged(nameof(QuickOrgPathPreview));
            }
        }
    }
    public string QuickOrgPathPreview => $"/orgs/{_quickOrgSlug}";
    public string QuickOrgError
    {
        get => _quickOrgError;
        set { SetProperty(ref _quickOrgError, value); OnPropertyChanged(nameof(HasQuickOrgError)); }
    }
    public bool HasQuickOrgError => !string.IsNullOrEmpty(_quickOrgError);

    private bool _isDeleteOrgConfirmOpen;
    private OrganizationInfo? _pendingDeleteOrg;
    private string _deleteOrgError = "";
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
    public string DeleteOrgError
    {
        get => _deleteOrgError;
        set { SetProperty(ref _deleteOrgError, value); OnPropertyChanged(nameof(HasDeleteOrgError)); }
    }
    public bool HasDeleteOrgError => !string.IsNullOrEmpty(_deleteOrgError);

    public string PrimaryBucketTitle => _personalWorkspacePath == "/" ? "System Workspace" : "Personal Workspace";
    public string PrimaryBucketSubtitle => _personalWorkspacePath == "/"
        ? "Không gian lưu trữ trung tâm dành cho quản trị hệ thống"
        : "Không gian lưu trữ cá nhân được bảo vệ riêng biệt";
    public bool IsWorkspacesTabActive => (IsFilesActive && _isBucketsOverviewVisible) || IsOrgSpaceActive;
    public bool IsExplorerTabActive => IsFilesActive && !_isBucketsOverviewVisible;
    public string WorkspacesNavBg => IsWorkspacesTabActive ? "#1E293B" : "Transparent";
    public string ExplorerNavBg => IsExplorerTabActive ? "#1E293B" : "Transparent";
    public string WorkspacesTabBg => IsWorkspacesTabActive ? "#EFF6FF" : "Transparent";
    public string WorkspacesTabFg => IsWorkspacesTabActive ? "#1D4ED8" : "#475569";
    public string ExplorerTabBg => IsExplorerTabActive ? "#EFF6FF" : "Transparent";
    public string ExplorerTabFg => IsExplorerTabActive ? "#1D4ED8" : "#475569";
    public bool IsTransfersActive => _activeSection == "transfers";
    public bool IsOrgsActive => _activeSection == "orgs";
    public bool IsUsersActive => _activeSection == "users";
    public bool IsGroupsActive => _activeSection == "groups";
    public bool IsGrantsActive => _activeSection == "grants";
    public bool IsRolesActive => _activeSection == "roles";
    public bool IsAdminSectionActive => _activeSection is "orgs" or "users" or "groups" or "grants" or "roles";
    public bool IsClusterActive => _activeSection == "cluster";
    public bool IsRepairActive => _activeSection == "repair";
    public RoleEditorViewModel? ActiveOrgSpaceRoleEditorVm => IsOrgSpaceActive && IsOrgSpaceRolesTab ? AdminPanelVm?.RoleEditorVm : null;
    public bool IsAuditActive => _activeSection == "audit";
    public string FilesNavBg => IsFilesActive ? "#1E293B" : "Transparent";
    public string SharedNavBg => IsSharedActive ? "#1E293B" : "Transparent";
    public string TransfersNavBg => IsTransfersActive ? "#1E293B" : "Transparent";
    public string OrgsNavBg => IsOrgsActive ? "#1E293B" : "Transparent";
    public string UsersNavBg => IsUsersActive ? "#1E293B" : "Transparent";
    public string GroupsNavBg => IsGroupsActive ? "#1E293B" : "Transparent";
    public string GrantsNavBg => IsGrantsActive ? "#1E293B" : "Transparent";
    public string RolesNavBg => IsRolesActive ? "#1E293B" : "Transparent";
    public bool IsAccessControlActive => _activeSection is "roles" or "grants";
    public string AccessControlNavBg => IsAccessControlActive ? "#1E293B" : "Transparent";
    public string RolesSubTabBg => IsRolesActive ? "#EFF6FF" : "Transparent";
    public string RolesSubTabFg => IsRolesActive ? "#1D4ED8" : "#475569";
    public string GrantsSubTabBg => IsGrantsActive ? "#EFF6FF" : "Transparent";
    public string GrantsSubTabFg => IsGrantsActive ? "#1D4ED8" : "#475569";
    public string ClusterNavBg => IsClusterActive ? "#1E293B" : "Transparent";
    public string RepairNavBg => IsRepairActive ? "#1E293B" : "Transparent";
    public string AuditNavBg => IsAuditActive ? "#1E293B" : "Transparent";

    public string SectionTitle
    {
        get => _sectionTitle;
        private set => SetProperty(ref _sectionTitle, value);
    }

    public string SectionSubtitle
    {
        get => _sectionSubtitle;
        private set => SetProperty(ref _sectionSubtitle, value);
    }

    public string QuotaSummary
    {
        get => _quotaSummary;
        private set => SetProperty(ref _quotaSummary, value);
    }

    public double QuotaPercent
    {
        get => _quotaPercent;
        private set => SetProperty(ref _quotaPercent, value);
    }

    public string ClusterSummary
    {
        get => _clusterSummary;
        private set => SetProperty(ref _clusterSummary, value);
    }

    public string ClusterHealthColor
    {
        get => _clusterHealthColor;
        private set => SetProperty(ref _clusterHealthColor, value);
    }

    public string OrgCountSummary
    {
        get => _orgCountSummary;
        private set => SetProperty(ref _orgCountSummary, value);
    }

    public string PersonalWorkspacePath
    {
        get => _personalWorkspacePath;
        private set => SetProperty(ref _personalWorkspacePath, value);
    }

    public ICommand NavigateFilesCommand { get; }
    public ICommand NavigateExplorerCommand { get; }
    public ICommand NavigateAccessControlCommand { get; }
    public ICommand OpenQuickCreateOrgCommand { get; }
    public ICommand CancelQuickCreateOrgCommand { get; }
    public ICommand ConfirmQuickCreateOrgCommand { get; }
    public ICommand NavigateSharedCommand { get; }
    public ICommand NavigateTransfersCommand { get; }
    public ICommand NavigateOrgsCommand { get; }
    public ICommand OpenOrganizationIamCommand { get; }
    public ICommand SelectOrgSpaceTabCommand { get; }
    public ICommand BackToOrganizationsCommand { get; }
    public ICommand DeleteActiveOrganizationCommand { get; }
    public ICommand ConfirmDeleteOrgCommand { get; }
    public ICommand CancelDeleteOrgCommand { get; }
    public ICommand NavigateUsersCommand { get; }
    public ICommand NavigateGroupsCommand { get; }
    public ICommand NavigateGrantsCommand { get; }
    public ICommand NavigateRolesCommand { get; }
    public ICommand NavigateClusterCommand { get; }
    public ICommand NavigateRepairCommand { get; }
    public ICommand NavigateAuditCommand { get; }
    public ICommand OpenPersonalWorkspaceCommand { get; }
    public ICommand OpenOrganizationRootCommand { get; }
    public ICommand RefreshDashboardCommand { get; }
    public ICommand SwitchToClassicUiCommand { get; }
    public ICommand LogoutCommand { get; }

    public B2EnterpriseShellViewModel(
        IDfsClient client,
        UserRef currentUser,
        Action onLogout,
        Action onSwitchToClassicUi,
        string endpointDisplay,
        string roleBadgeText,
        bool isSystemAdmin,
        bool hasAdminPanelAccess,
        bool canManageRoles,
        bool canViewCluster,
        bool canViewAudit,
        string initialSection = "files")
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        CurrentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
        _onLogout = onLogout ?? throw new ArgumentNullException(nameof(onLogout));
        _onSwitchToClassicUi = onSwitchToClassicUi ?? throw new ArgumentNullException(nameof(onSwitchToClassicUi));
        EndpointDisplay = endpointDisplay;
        RoleBadgeText = roleBadgeText;
        IsSystemAdmin = isSystemAdmin;
        HasAdminPanelAccess = hasAdminPanelAccess;
        CanViewCluster = canViewCluster;
        CanViewAudit = canViewAudit;
        _personalWorkspacePath = isSystemAdmin ? "/" : $"/home/{currentUser.Username}";

        FileBrowserVm = new FileBrowserViewModel(_client, currentUser, isSystemAdmin: isSystemAdmin, canInspectInfrastructure: isSystemAdmin || canViewCluster)
        {
            IsEnterpriseMode = true,
            BackToBucketsAction = ShowBucketsOverviewPage
        };
        TransferManagerVm = new TransferManagerViewModel(_client)
        {
            NewUploadPath = _personalWorkspacePath
        };

        FileBrowserVm.DownloadRequested = item =>
        {
            TransferManagerVm.QueueNewDownload(item.Path, item.Name, item.Raw.Size);
        };
        FileBrowserVm.DownloadVersionRequested = (path, localFileName, size, version) =>
        {
            TransferManagerVm.QueueNewDownload(path, localFileName, size, version);
        };
        FileBrowserVm.DownloadToPathRequested = (path, localFileName, size, version, localFilePath) =>
        {
            TransferManagerVm.QueueNewDownload(path, localFileName, size, version, localFilePath);
        };
        FileBrowserVm.UploadRequested = (fileName, destinationFolder, sizeBytes, baseVersion, localFilePath) =>
        {
            TransferManagerVm.QueueNewUpload(fileName, destinationFolder, sizeBytes, baseVersion, localFilePath);
        };
        FileBrowserVm.WorkspaceMutated = () => _ = RefreshDashboardMetricsAsync();
        TransferManagerVm.TransferCompleted = () => _ = RefreshDashboardMetricsAsync();
        TransferManagerVm.UploadPermissionDenied = FileBrowserVm.ShowUploadPermissionDenied;

        AdminPanelVm = new AdminPanelViewModel(_client, canManageRoles, currentUser.Id);
        AdminPanelVm.OrganizationsChanged = () => _ = RefreshDashboardMetricsAndActiveOrgAsync();

        FileBrowserVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FileBrowserViewModel.DisplayCurrentPath) && IsFilesActive && !IsBucketsOverviewVisible)
            {
                SectionSubtitle = $"Đường dẫn: {FileBrowserVm.DisplayCurrentPath}";
            }
        };

        if (canViewCluster)
        {
            RepairProgressVm = new RepairProgressViewModel(_client, initialFilterMode: RepairFilterMode.Everything);
            ClusterStatusVm = new ClusterStatusViewModel(_client, onOpenRepairProgress: () => _ = OpenRepairSectionAsync());
        }

        if (canViewAudit)
        {
            AuditLogVm = new AuditLogViewModel(_client);
        }

        NavigateFilesCommand = new RelayCommand(() =>
        {
            _userNavigated = true;
            ShowBucketsOverviewPage();
        });
        NavigateExplorerCommand = new AsyncRelayCommand(async () =>
        {
            _userNavigated = true;
            await OpenFilesSectionAsync(PersonalWorkspacePath);
        });
        NavigateSharedCommand = new AsyncRelayCommand(async () =>
        {
            _userNavigated = true;
            await OpenSharedSectionAsync();
        });
        NavigateTransfersCommand = new RelayCommand(() =>
        {
            _userNavigated = true;
            ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
            ActiveSection = "transfers";
            SectionTitle = "Truyền tải";
            SectionSubtitle = "Theo dõi tiến trình tải lên và tải xuống theo thời gian thực";
        });
        NavigateOrgsCommand = new AsyncRelayCommand(async () =>
        {
            _userNavigated = true;
            await OpenOrganizationsTabAsync();
        });
        OpenOrganizationIamCommand = new AsyncRelayCommand(async param =>
        {
            if (param is OrganizationInfo org)
            {
                _userNavigated = true;
                await OpenOrganizationSpaceAsync(org, initialTabIndex: 1);
            }
        });
        SelectOrgSpaceTabCommand = new RelayCommand(param =>
        {
            if (param is string s && int.TryParse(s, out var idx))
            {
                if (idx is 3 or 4 && AdminPanelVm?.IsCurrentUserSelectedOrgAdmin != true)
                    return;
                OrgSpaceTabIndex = idx;
                if (AdminPanelVm != null && idx >= 1)
                {
                    AdminPanelVm.OrgIamSubTabIndex = idx - 1;
                    if (idx == 3) AdminPanelVm.RefreshSelectedOrgIamCommand.Execute(null);
                }
            }
        });
        BackToOrganizationsCommand = new RelayCommand(ShowBucketsOverviewPage);
        DeleteActiveOrganizationCommand = new RelayCommand(() =>
        {
            if (ActiveOrganization is null) return;
            PendingDeleteOrg = ActiveOrganization;
            DeleteOrgError = "";
            IsDeleteOrgConfirmOpen = true;
        });
        CancelDeleteOrgCommand = new RelayCommand(() =>
        {
            IsDeleteOrgConfirmOpen = false;
            PendingDeleteOrg = null;
            DeleteOrgError = "";
        });
        ConfirmDeleteOrgCommand = new AsyncRelayCommand(async () =>
        {
            var target = PendingDeleteOrg ?? ActiveOrganization;
            if (target is null || AdminPanelVm is null) return;
            DeleteOrgError = "";
            try
            {
                await _client.DeleteOrganizationAsync(target.Id);
                IsDeleteOrgConfirmOpen = false;
                PendingDeleteOrg = null;
                await RefreshDashboardMetricsAsync();
                await AdminPanelVm.LoadDataAsync();
                ShowBucketsOverviewPage();
            }
            catch (Exception ex)
            {
                DeleteOrgError = $"Không thể xóa tổ chức: {ex.Message}";
                AdminPanelVm.StatusMessage = DeleteOrgError;
                AdminPanelVm.StatusIsError = true;
            }
        });

        NavigateUsersCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenAdminTabAsync("users", 0, "Người dùng", "Tạo tài khoản, quản lý trạng thái và đặt lại mật khẩu"); },
            canExecute: () => HasAdminPanelAccess);
        NavigateGroupsCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenAdminTabAsync("groups", 1, "Nhóm", "Tổ chức thành viên theo phòng ban hoặc dự án"); },
            canExecute: () => HasAdminPanelAccess);
        NavigateGrantsCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenAdminTabAsync("grants", 2, "IAM Hệ thống", "Gán quyền chi tiết cho từng tài nguyên theo Người dùng hoặc Nhóm"); },
            canExecute: () => HasAdminPanelAccess);
        NavigateRolesCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenAdminTabAsync("roles", 3, "IAM Hệ thống", "Tạo vai trò và cấu hình bộ quyền chi tiết theo phạm vi"); },
            canExecute: () => HasAdminPanelAccess);
        NavigateAccessControlCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenAdminTabAsync("roles", 3, "IAM Hệ thống", "Tạo vai trò, bộ quyền và phân quyền chi tiết cho từng tài nguyên"); },
            canExecute: () => HasAdminPanelAccess);
        NavigateClusterCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenClusterSectionAsync(); },
            canExecute: () => CanViewCluster);
        NavigateRepairCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenRepairSectionAsync(); },
            canExecute: () => CanViewCluster);
        NavigateAuditCommand = new AsyncRelayCommand(
            async () => { _userNavigated = true; await OpenAuditSectionAsync(); },
            canExecute: () => CanViewAudit);

        OpenQuickCreateOrgCommand = new RelayCommand(() =>
        {
            _quickOrgName = "";
            _quickOrgSlug = "";
            _quickOrgSlugEdited = false;
            OnPropertyChanged(nameof(QuickOrgName));
            OnPropertyChanged(nameof(QuickOrgSlug));
            QuickOrgError = "";
            IsQuickCreateOrgDialogOpen = true;
        });
        CancelQuickCreateOrgCommand = new RelayCommand(() => IsQuickCreateOrgDialogOpen = false);
        ConfirmQuickCreateOrgCommand = new AsyncRelayCommand(async () =>
        {
            QuickOrgError = "";
            var name = (QuickOrgName ?? "").Trim();
            var slug = (QuickOrgSlug ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(slug))
            {
                QuickOrgError = "Vui lòng nhập đầy đủ tên tổ chức và định danh.";
                return;
            }
            try
            {
                await _client.CreateOrganizationAsync(name, slug);
                IsQuickCreateOrgDialogOpen = false;
                await RefreshDashboardMetricsAsync();
                if (AdminPanelVm is not null) await AdminPanelVm.LoadDataAsync();
            }
            catch (Dfs.Shared.Messages.DfsException ex) when (ex.Code == Dfs.Shared.Messages.ErrorCode.AlreadyExists)
            {
                _quickOrgSlug = OrganizationSlug.Suggest(slug, QuickOrganizations.Select(o => o.Slug).Append(slug));
                _quickOrgSlugEdited = true;
                OnPropertyChanged(nameof(QuickOrgSlug));
                OnPropertyChanged(nameof(QuickOrgPathPreview));
                QuickOrgError = "Định danh đã tồn tại. Vui lòng kiểm tra định danh gợi ý và tạo lại.";
            }
            catch (Exception ex)
            {
                QuickOrgError = ex.Message;
            }
        });
        OpenPersonalWorkspaceCommand = new AsyncRelayCommand(async () =>
        {
            _userNavigated = true;
            await OpenFilesSectionAsync(PersonalWorkspacePath, PrimaryBucketTitle);
        });
        OpenOrganizationRootCommand = new AsyncRelayCommand(async param =>
        {
            if (param is OrganizationInfo org)
            {
                _userNavigated = true;
                await OpenOrganizationSpaceAsync(org, initialTabIndex: 0);
            }
        });
        RefreshDashboardCommand = new AsyncRelayCommand(async () => await RefreshDashboardMetricsAsync());
        SwitchToClassicUiCommand = new RelayCommand(() => _onSwitchToClassicUi());
        LogoutCommand = new RelayCommand(() => _onLogout());

        _ = InitializeAsync(initialSection);
    }

    private async Task InitializeAsync(string initialSection)
    {
        await RefreshDashboardMetricsAsync();
        if (_disposed || _userNavigated) return;
        if (IsSystemAdmin)
        {
            if (CanViewCluster)
            {
                await OpenClusterSectionAsync();
            }
            else if (HasAdminPanelAccess)
            {
                await OpenAdminTabAsync("users", 0, "Người dùng", "Quản lý tài khoản người dùng và hạn mức lưu trữ");
            }
            else if (CanViewAudit)
            {
                await OpenAuditSectionAsync();
            }
        }
        else if (initialSection == "cluster" && CanViewCluster)
        {
            await OpenClusterSectionAsync();
        }
        else
        {
            ShowBucketsOverviewPage();
        }
    }

    private async Task RefreshDashboardMetricsAndActiveOrgAsync()
    {
        await RefreshDashboardMetricsAsync();
        if (IsOrgSpaceActive && ActiveOrganization != null)
        {
            var updated = QuickOrganizations.FirstOrDefault(o => string.Equals(o.Id, ActiveOrganization.Id, StringComparison.Ordinal));
            if (updated != null)
            {
                ActiveOrganization = updated;
                SectionSubtitle = $"Tổ chức · {updated.Slug} · {updated.MemberIds.Count} thành viên";
            }
        }
    }

    private async Task RefreshDashboardMetricsAsync()
    {
        if (_disposed) return;
        await _metricsRefreshGate.WaitAsync();
        try
        {
            if (_disposed) return;
            await RefreshDashboardMetricsCoreAsync();
        }
        finally
        {
            _metricsRefreshGate.Release();
        }
    }

    private async Task RefreshDashboardMetricsCoreAsync()
    {
        try
        {
            var ws = await _client.GetWorkspaceInfoAsync();
            if (_disposed) return;
            if (!IsSystemAdmin && !string.IsNullOrWhiteSpace(ws.HomePath))
            {
                PersonalWorkspacePath = ws.HomePath;
                if (!_workspaceRootInitialized)
                {
                    _workspaceRootInitialized = true;
                    FileBrowserVm.UpdatePersonalWorkspaceRoot(ws.HomePath, ws.IsAdmin);
                    TransferManagerVm.NewUploadPath = ws.HomePath;
                }
                else
                {
                    FileBrowserVm.UpdatePersonalWorkspaceRoot(ws.HomePath, ws.IsAdmin);
                }
            }
            var usedMb = ws.UsedBytes / (1024.0 * 1024.0);
            var quotaGb = ws.QuotaLimitBytes / (1024.0 * 1024.0 * 1024.0);
            QuotaSummary = ws.QuotaLimitBytes > 0
                ? $"{FormatBytes(ws.UsedBytes)} / {quotaGb:0.##} GiB"
                : $"{FormatBytes(ws.UsedBytes)} · Không giới hạn";
            QuotaPercent = ws.QuotaLimitBytes > 0
                ? Math.Min(100.0, (ws.UsedBytes * 100.0) / ws.QuotaLimitBytes)
                : 0;
        }
        catch
        {
            QuotaSummary = IsSystemAdmin ? "Cluster Root · Không giới hạn" : "Không thể tải hạn mức";
        }

        try
        {
            var orgs = await _client.ListOrganizationsAsync();
            QuickOrganizations.Clear();
            foreach (var o in orgs) QuickOrganizations.Add(o);
            OrgCountSummary = orgs.Count == 1 ? "1 Tổ chức" : $"{orgs.Count} Tổ chức";
        }
        catch
        {
            OrgCountSummary = "0 Tổ chức";
        }

        if (CanViewCluster)
        {
            try
            {
                var status = await _client.ClusterStatusDetailsAsync();
                var metaNodes = status.MetadataNodes ?? [];
                var aliveMeta = metaNodes.Count(m => m.Health == MetadataNodeHealth.Alive);
                var aliveData = status.DataServers.Count(d => d.Status == DataServerStatus.Alive);
                ClusterSummary = $"{aliveMeta}/{metaNodes.Count} Metadata · {aliveData}/{status.DataServers.Count} Data";
                ClusterHealthColor = (aliveMeta == metaNodes.Count && aliveData >= 3) ? "#059669" : "#D97706";
            }
            catch
            {
                ClusterSummary = "Mất kết nối";
                ClusterHealthColor = "#DC2626";
            }
        }
        else
        {
            ClusterSummary = "3x Replicated HA";
            ClusterHealthColor = "#059669";
        }
    }

    private void ShowBucketsOverviewPage()
    {
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveOrganization = null;
        ActiveSection = "files";
        IsBucketsOverviewVisible = true;
        SectionTitle = "Tổ chức";
        SectionSubtitle = "Chọn tổ chức để mở không gian làm việc và quản trị IAM độc lập";
    }

    private async Task OpenOrganizationSpaceAsync(OrganizationInfo org, int initialTabIndex = 0)
    {
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveOrganization = org;
        ActiveSection = "org-space";
        OrgSpaceTabIndex = initialTabIndex;
        SectionTitle = org.Name;
        SectionSubtitle = $"Tổ chức · {org.Slug} · {org.MemberIds.Count} thành viên";

        if (AdminPanelVm != null)
        {
            await AdminPanelVm.LoadDataAsync();
            await AdminPanelVm.SelectOrganizationAsync(org.Id);
            if (!AdminPanelVm.IsCurrentUserSelectedOrgAdmin && OrgSpaceTabIndex is 3 or 4)
            {
                OrgSpaceTabIndex = 0;
            }
            else if (initialTabIndex >= 1)
            {
                AdminPanelVm.OrgIamSubTabIndex = initialTabIndex - 1;
            }
        }

        await FileBrowserVm.OpenBucketRootAsync(org.RootPath);
    }

    private async Task OpenFilesSectionAsync(string targetPath, string? rootLabel = null)
    {
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveOrganization = null;
        ActiveSection = "files";
        IsBucketsOverviewVisible = false;
        var matchedOrg = QuickOrganizations.FirstOrDefault(o =>
            string.Equals(o.RootPath, targetPath, StringComparison.OrdinalIgnoreCase));
        SectionTitle = matchedOrg is not null ? matchedOrg.Name : PrimaryBucketTitle;
        SectionSubtitle = "Đường dẫn: /";
        await FileBrowserVm.OpenBucketRootAsync(targetPath);
        SectionSubtitle = $"Đường dẫn: {FileBrowserVm.DisplayCurrentPath}";
    }

    private async Task OpenSharedSectionAsync()
    {
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveSection = "shared";
        SectionTitle = "Shared With Me";
        SectionSubtitle = "Folders and files shared via User or Group Role Bindings";
        await FileBrowserVm.EnterSharedModeAsync();
    }

    private async Task OpenOrganizationsTabAsync()
    {
        if (AdminPanelVm is null) return;
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveSection = "orgs";
        SectionTitle = "Tổ chức & IAM";
        SectionSubtitle = "Quản trị độc lập thành viên, phân quyền tài nguyên và vai trò cho từng tổ chức";
        AdminPanelVm.SelectedTabIndex = 4;
        await AdminPanelVm.LoadDataAsync();
    }

    private async Task OpenAdminTabAsync(string sectionKey, int tabIndex, string title, string subtitle)
    {
        if (!HasAdminPanelAccess || AdminPanelVm is null) return;
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveSection = sectionKey;
        SectionTitle = title;
        SectionSubtitle = subtitle;
        AdminPanelVm.SelectedTabIndex = tabIndex;
        await AdminPanelVm.LoadDataAsync();
        if (tabIndex == 3 && !AdminPanelVm.RoleEditorVm.HasUnsavedChanges)
        {
            await AdminPanelVm.RoleEditorVm.LoadRolesAsync();
        }
    }

    private async Task OpenClusterSectionAsync()
    {
        if (ClusterStatusVm is null) return;
        RepairProgressVm?.Deactivate();
        ActiveSection = "cluster";
        SectionTitle = "Trạng thái cụm lưu trữ";
        SectionSubtitle = "Giám sát tình trạng các nút Metadata và Data Server theo thời gian thực";
        await ClusterStatusVm.ActivateAsync();
    }

    private async Task OpenRepairSectionAsync()
    {
        if (!CanViewCluster || RepairProgressVm is null) return;
        ClusterStatusVm?.Deactivate();
        ActiveSection = "repair";
        SectionTitle = "Bản sao & Phục hồi dữ liệu";
        SectionSubtitle = "Giám sát phân bổ bản sao 3x trên Data Server và tiến trình tự phục hồi (Self-Healing)";
        await RepairProgressVm.ActivateAsync();
    }


    private async Task OpenAuditSectionAsync()
    {
        if (!CanViewAudit || AuditLogVm is null) return;
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        ActiveSection = "audit";
        SectionTitle = "Nhật ký kiểm toán";
        SectionSubtitle = "Lịch sử kiểm tra quyền truy cập và thao tác quản trị hệ thống";
        await AuditLogVm.LoadAuditAsync();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KiB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MiB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GiB";
    }

    private static bool IsUploadInCurrentDirectory(string? destinationFilePath, string? currentPath)
    {
        if (string.IsNullOrWhiteSpace(destinationFilePath) || string.IsNullOrWhiteSpace(currentPath))
        {
            return false;
        }

        var normalizedDest = destinationFilePath.Replace('\\', '/').TrimEnd('/');
        var lastSlash = normalizedDest.LastIndexOf('/');
        var parentDir = lastSlash <= 0 ? "/" : normalizedDest[..lastSlash];

        var normalizedCurrent = currentPath.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normalizedCurrent)) normalizedCurrent = "/";

        return string.Equals(parentDir, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClusterStatusVm?.Deactivate();
        RepairProgressVm?.Deactivate();
        if (ClusterStatusVm is IDisposable c) c.Dispose();
        if (RepairProgressVm is IDisposable r) r.Dispose();
        TransferManagerVm.Dispose();
        FileBrowserVm.Dispose();
    }
}
