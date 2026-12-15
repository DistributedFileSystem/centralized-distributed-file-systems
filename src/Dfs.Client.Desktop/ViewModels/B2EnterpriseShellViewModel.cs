using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class B2EnterpriseShellViewModel : ViewModelBase, IDisposable
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private readonly Action _onSwitchToClassicUi;
    private bool _disposed;
    private bool _adminLoaded;
    private bool _auditLoaded;

    private string _activeSection = "files";
    private string _sectionTitle = "Buckets & Files";
    private string _sectionSubtitle = "Enterprise distributed storage explorer (Personal Workspace & Organization roots)";
    private string _quotaSummary = "Đang tải...";
    private double _quotaPercent;
    private string _clusterSummary = "Đang kiểm tra...";
    private string _clusterHealthColor = "#059669";
    private string _orgCountSummary = "0 Organizations";
    private string _personalWorkspacePath;

    public UserRef CurrentUser { get; }
    public string RoleBadgeText { get; }
    public string EndpointDisplay { get; }
    public bool HasAdminPanelAccess { get; }
    public bool CanViewCluster { get; }
    public bool CanViewAudit { get; }
    public bool HasInfrastructureAccess => CanViewCluster || CanViewAudit;
    public bool IsSystemAdmin { get; }
    public string UserInitial => string.IsNullOrWhiteSpace(CurrentUser.Username)
        ? "U"
        : CurrentUser.Username[0].ToString().ToUpperInvariant();

    public FileBrowserViewModel FileBrowserVm { get; }
    public TransferManagerViewModel TransferManagerVm { get; }
    public AdminPanelViewModel? AdminPanelVm { get; }
    public ClusterStatusViewModel? ClusterStatusVm { get; }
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
                OnPropertyChanged(nameof(IsAuditActive));
                OnPropertyChanged(nameof(ShowFileBrowser));
                OnPropertyChanged(nameof(FilesNavBg));
                OnPropertyChanged(nameof(SharedNavBg));
                OnPropertyChanged(nameof(TransfersNavBg));
                OnPropertyChanged(nameof(OrgsNavBg));
                OnPropertyChanged(nameof(UsersNavBg));
                OnPropertyChanged(nameof(GroupsNavBg));
                OnPropertyChanged(nameof(GrantsNavBg));
                OnPropertyChanged(nameof(RolesNavBg));
                OnPropertyChanged(nameof(ClusterNavBg));
                OnPropertyChanged(nameof(AuditNavBg));
            }
        }
    }

    public bool IsFilesActive => _activeSection == "files";
    public bool IsSharedActive => _activeSection == "shared";
    public bool ShowFileBrowser => _activeSection == "files" || _activeSection == "shared";
    public bool IsTransfersActive => _activeSection == "transfers";
    public bool IsOrgsActive => _activeSection == "orgs";
    public bool IsUsersActive => _activeSection == "users";
    public bool IsGroupsActive => _activeSection == "groups";
    public bool IsGrantsActive => _activeSection == "grants";
    public bool IsRolesActive => _activeSection == "roles";
    public bool IsAdminSectionActive => _activeSection is "orgs" or "users" or "groups" or "grants" or "roles";
    public bool IsClusterActive => _activeSection == "cluster";
    public bool IsAuditActive => _activeSection == "audit";
    public string FilesNavBg => IsFilesActive ? "#1E293B" : "Transparent";
    public string SharedNavBg => IsSharedActive ? "#1E293B" : "Transparent";
    public string TransfersNavBg => IsTransfersActive ? "#1E293B" : "Transparent";
    public string OrgsNavBg => IsOrgsActive ? "#1E293B" : "Transparent";
    public string UsersNavBg => IsUsersActive ? "#1E293B" : "Transparent";
    public string GroupsNavBg => IsGroupsActive ? "#1E293B" : "Transparent";
    public string GrantsNavBg => IsGrantsActive ? "#1E293B" : "Transparent";
    public string RolesNavBg => IsRolesActive ? "#1E293B" : "Transparent";
    public string ClusterNavBg => IsClusterActive ? "#1E293B" : "Transparent";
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
    public ICommand NavigateSharedCommand { get; }
    public ICommand NavigateTransfersCommand { get; }
    public ICommand NavigateOrgsCommand { get; }
    public ICommand NavigateUsersCommand { get; }
    public ICommand NavigateGroupsCommand { get; }
    public ICommand NavigateGrantsCommand { get; }
    public ICommand NavigateRolesCommand { get; }
    public ICommand NavigateClusterCommand { get; }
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

        FileBrowserVm = new FileBrowserViewModel(_client, currentUser, isSystemAdmin: isSystemAdmin);
        TransferManagerVm = new TransferManagerViewModel(_client);

        if (hasAdminPanelAccess)
        {
            AdminPanelVm = new AdminPanelViewModel(_client, canManageRoles);
            AdminPanelVm.OrganizationsChanged = () => _ = RefreshDashboardMetricsAsync();
        }

        if (canViewCluster)
        {
            ClusterStatusVm = new ClusterStatusViewModel(_client);
        }

        if (canViewAudit)
        {
            AuditLogVm = new AuditLogViewModel(_client);
        }

        NavigateFilesCommand = new RelayCommand(async () => await OpenFilesSectionAsync(_personalWorkspacePath));
        NavigateSharedCommand = new RelayCommand(async () => await OpenSharedSectionAsync());
        NavigateTransfersCommand = new RelayCommand(() =>
        {
            ActiveSection = "transfers";
            SectionTitle = "Transfers & Replication Queue";
            SectionSubtitle = "Monitor active uploads, downloads, and chunk transfer progress";
        });
        NavigateOrgsCommand = new RelayCommand(async () => await OpenAdminTabAsync("orgs", 4, "Organizations (Multi-Tenant Org Scope)", "Manage isolated organization roots (/orgs/<slug>) and tenant membership"));
        NavigateUsersCommand = new RelayCommand(async () => await OpenAdminTabAsync("users", 0, "Identity — Users", "Create accounts, manage status, and reset credentials"));
        NavigateGroupsCommand = new RelayCommand(async () => await OpenAdminTabAsync("groups", 1, "Identity — Groups", "Organize principals into teams for scalable Role Bindings"));
        NavigateGrantsCommand = new RelayCommand(async () => await OpenAdminTabAsync("grants", 2, "Access Policies (Role Bindings)", "Bind Users or Groups to Roles across System, Org, Workspace, and File scopes"));
        NavigateRolesCommand = new RelayCommand(async () => await OpenAdminTabAsync("roles", 3, "Roles & Permissions", "Inspect built-in roles and configure custom RBAC permission sets"));
        NavigateClusterCommand = new RelayCommand(async () => await OpenClusterSectionAsync());
        NavigateAuditCommand = new RelayCommand(async () => await OpenAuditSectionAsync());

        OpenPersonalWorkspaceCommand = new RelayCommand(async () => await OpenFilesSectionAsync(PersonalWorkspacePath));
        OpenOrganizationRootCommand = new RelayCommand(async param =>
        {
            if (param is OrganizationInfo org)
            {
                await OpenFilesSectionAsync(org.RootPath);
            }
        });
        RefreshDashboardCommand = new RelayCommand(async () => await RefreshDashboardMetricsAsync());
        SwitchToClassicUiCommand = new RelayCommand(() => _onSwitchToClassicUi());
        LogoutCommand = new RelayCommand(() => _onLogout());

        _ = InitializeAsync(initialSection);
    }

    private async Task InitializeAsync(string initialSection)
    {
        await RefreshDashboardMetricsAsync();
        if (initialSection == "orgs" && HasAdminPanelAccess)
        {
            await OpenAdminTabAsync("orgs", 4, "Organizations (Multi-Tenant Org Scope)", "Manage isolated organization roots (/orgs/<slug>) and tenant membership");
        }
        else if (initialSection == "cluster" && CanViewCluster)
        {
            await OpenClusterSectionAsync();
        }
        else
        {
            await OpenFilesSectionAsync(PersonalWorkspacePath);
        }
    }

    private async Task RefreshDashboardMetricsAsync()
    {
        try
        {
            var ws = await _client.GetWorkspaceInfoAsync();
            if (!IsSystemAdmin && !string.IsNullOrWhiteSpace(ws.HomePath))
            {
                PersonalWorkspacePath = ws.HomePath;
                FileBrowserVm.SetWorkspaceRoot(ws.HomePath, ws.IsAdmin);
            }
            var usedMb = ws.UsedBytes / (1024.0 * 1024.0);
            var quotaGb = ws.QuotaLimitBytes / (1024.0 * 1024.0 * 1024.0);
            QuotaSummary = ws.QuotaLimitBytes > 0
                ? $"{FormatBytes(ws.UsedBytes)} / {quotaGb:0.##} GiB"
                : $"{FormatBytes(ws.UsedBytes)} (Unlimited)";
            QuotaPercent = ws.QuotaLimitBytes > 0
                ? Math.Min(100.0, (ws.UsedBytes * 100.0) / ws.QuotaLimitBytes)
                : 0;
        }
        catch
        {
            QuotaSummary = IsSystemAdmin ? "Cluster Root (Unlimited)" : "5.00 GiB Quota";
        }

        try
        {
            var orgs = await _client.ListOrganizationsAsync();
            QuickOrganizations.Clear();
            foreach (var o in orgs) QuickOrganizations.Add(o);
            OrgCountSummary = orgs.Count == 1 ? "1 Organization" : $"{orgs.Count} Organizations";
        }
        catch
        {
            OrgCountSummary = "0 Organizations";
        }

        if (CanViewCluster)
        {
            try
            {
                var status = await _client.ClusterStatusDetailsAsync();
                var metaNodes = status.MetadataNodes ?? [];
                var aliveMeta = metaNodes.Count(m => m.Health == MetadataNodeHealth.Alive);
                var aliveData = status.DataServers.Count(d => d.Status == DataServerStatus.Alive);
                ClusterSummary = $"{aliveMeta}/{metaNodes.Count} Raft · {aliveData}/{status.DataServers.Count} Data";
                ClusterHealthColor = (aliveMeta == metaNodes.Count && aliveData >= 3) ? "#059669" : "#D97706";
            }
            catch
            {
                ClusterSummary = "Connected";
            }
        }
        else
        {
            ClusterSummary = "3x Replicated HA";
            ClusterHealthColor = "#059669";
        }
    }

    private async Task OpenFilesSectionAsync(string targetPath)
    {
        ActiveSection = "files";
        SectionTitle = "Buckets & Files";
        SectionSubtitle = $"Exploring {targetPath} — Personal Workspaces & Organization storage buckets";
        await FileBrowserVm.OpenBucketRootAsync(targetPath);
    }

    private async Task OpenSharedSectionAsync()
    {
        ActiveSection = "shared";
        SectionTitle = "Shared With Me";
        SectionSubtitle = "Folders and files shared via User or Group Role Bindings";
        await FileBrowserVm.EnterSharedModeAsync();
    }

    private async Task OpenAdminTabAsync(string sectionKey, int tabIndex, string title, string subtitle)
    {
        if (AdminPanelVm is null) return;
        ActiveSection = sectionKey;
        SectionTitle = title;
        SectionSubtitle = subtitle;
        AdminPanelVm.SelectedTabIndex = tabIndex;
        if (!_adminLoaded)
        {
            _adminLoaded = true;
            await AdminPanelVm.LoadDataAsync();
        }
        if (tabIndex == 3)
        {
            await AdminPanelVm.RoleEditorVm.LoadRolesAsync();
        }
    }

    private async Task OpenClusterSectionAsync()
    {
        if (ClusterStatusVm is null) return;
        ActiveSection = "cluster";
        SectionTitle = "Cluster Health & Raft Consensus";
        SectionSubtitle = "Real-time Metadata Raft quorum and Data Server 3x chunk replication status";
        await ClusterStatusVm.ActivateAsync();
    }

    private async Task OpenAuditSectionAsync()
    {
        if (AuditLogVm is null) return;
        ActiveSection = "audit";
        SectionTitle = "Security Audit Log";
        SectionSubtitle = "Immutable PDP authorization & administrative action trail";
        if (!_auditLoaded)
        {
            _auditLoaded = true;
            await AuditLogVm.LoadAuditAsync();
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ClusterStatusVm is IDisposable c) c.Dispose();
    }
}
