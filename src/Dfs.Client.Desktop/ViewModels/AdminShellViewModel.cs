using System;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class AdminShellViewModel : ViewModelBase, IDisposable
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private readonly Action? _onSwitchToUserShell;
    private object _currentPage;
    private string _activeSection = "users";

    public UserRef CurrentUser { get; }
    public bool HasAdminPanelAccess { get; }
    public bool CanViewCluster { get; }
    public bool CanViewRepair => CanViewCluster || HasAdminPanelAccess;
    public bool CanViewAudit { get; }
    public bool CanSwitchToUserShell => _onSwitchToUserShell is not null;
    public string RoleBadgeText => HasAdminPanelAccess
        ? "SYSTEM ADMIN"
        : (CanViewAudit || CanViewCluster ? "AUDITOR" : "USER");

    public AdminPanelViewModel AdminPanelVm { get; }
    public ClusterStatusViewModel ClusterStatusVm { get; }
    public RepairProgressViewModel RepairProgressVm { get; }
    public AuditLogViewModel AuditLogVm { get; }

    public object CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public string ActiveSection
    {
        get => _activeSection;
        private set
        {
            if (SetProperty(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(UsersButtonBackground));
                OnPropertyChanged(nameof(GroupsButtonBackground));
                OnPropertyChanged(nameof(OrganizationsButtonBackground));
                OnPropertyChanged(nameof(GrantsButtonBackground));
                OnPropertyChanged(nameof(RolesButtonBackground));
                OnPropertyChanged(nameof(ClusterButtonBackground));
                OnPropertyChanged(nameof(RepairButtonBackground));
                OnPropertyChanged(nameof(AuditLogButtonBackground));
            }
        }
    }

    public string UsersButtonBackground => _activeSection == "users" ? "#7C3AED" : "Transparent";
    public string GroupsButtonBackground => _activeSection == "groups" ? "#7C3AED" : "Transparent";
    public string OrganizationsButtonBackground => _activeSection == "orgs" ? "#7C3AED" : "Transparent";
    public string GrantsButtonBackground => _activeSection == "grants" ? "#7C3AED" : "Transparent";
    public string RolesButtonBackground => _activeSection == "roles" ? "#7C3AED" : "Transparent";
    public string ClusterButtonBackground => _activeSection == "cluster" ? "#7C3AED" : "Transparent";
    public string RepairButtonBackground => _activeSection == "repair" ? "#7C3AED" : "Transparent";
    public string AuditLogButtonBackground => _activeSection == "audit" ? "#7C3AED" : "Transparent";

    public ICommand NavigateUsersCommand { get; }
    public ICommand NavigateGroupsCommand { get; }
    public ICommand NavigateOrganizationsCommand { get; }
    public ICommand NavigateGrantsCommand { get; }
    public ICommand NavigateRolesCommand { get; }
    public ICommand NavigateClusterCommand { get; }
    public ICommand NavigateRepairCommand { get; }
    public ICommand NavigateAuditLogCommand { get; }
    public ICommand SwitchToUserShellCommand { get; }
    public ICommand LogoutCommand { get; }

    public AdminShellViewModel(
        IDfsClient client,
        UserRef user,
        Action onLogout,
        bool canManageRoles = true,
        bool canViewAudit = true,
        bool canViewCluster = true,
        bool hasAdminPanelAccess = true,
        Action? onSwitchToUserShell = null)
    {
        _client = client;
        CurrentUser = user;
        _onLogout = onLogout;
        _onSwitchToUserShell = onSwitchToUserShell;
        HasAdminPanelAccess = hasAdminPanelAccess;
        CanViewCluster = canViewCluster;
        CanViewAudit = canViewAudit;

        AdminPanelVm = new AdminPanelViewModel(_client, canManageRoles);
        RepairProgressVm = new RepairProgressViewModel(_client);
        ClusterStatusVm = new ClusterStatusViewModel(_client, () => NavigateRepairCommand!.Execute(null));
        AuditLogVm = new AuditLogViewModel(_client);
        _currentPage = AdminPanelVm;

        NavigateUsersCommand = new AsyncRelayCommand(async () =>
        {
            if (!HasAdminPanelAccess) return;
            ClusterStatusVm.Deactivate();
            RepairProgressVm.Deactivate();
            ActiveSection = "users";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 0;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateGroupsCommand = new AsyncRelayCommand(async () =>
        {
            if (!HasAdminPanelAccess) return;
            ClusterStatusVm.Deactivate();
            RepairProgressVm.Deactivate();
            ActiveSection = "groups";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 1;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateOrganizationsCommand = new AsyncRelayCommand(async () =>
        {
            if (!HasAdminPanelAccess) return;
            ClusterStatusVm.Deactivate();
            RepairProgressVm.Deactivate();
            ActiveSection = "orgs";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 4;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateGrantsCommand = new AsyncRelayCommand(async () =>
        {
            if (!HasAdminPanelAccess) return;
            ClusterStatusVm.Deactivate();
            RepairProgressVm.Deactivate();
            ActiveSection = "grants";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 2;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateRolesCommand = new AsyncRelayCommand(async () =>
        {
            if (!HasAdminPanelAccess) return;
            ClusterStatusVm.Deactivate();
            RepairProgressVm.Deactivate();
            ActiveSection = "roles";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 3;
            if (!AdminPanelVm.RoleEditorVm.HasUnsavedChanges)
            {
                await AdminPanelVm.RoleEditorVm.LoadRolesAsync();
            }
        });

        NavigateClusterCommand = new AsyncRelayCommand(async () =>
        {
            if (!CanViewCluster) return;
            RepairProgressVm.Deactivate();
            ActiveSection = "cluster";
            CurrentPage = ClusterStatusVm;
            await ClusterStatusVm.ActivateAsync();
        });

        NavigateRepairCommand = new AsyncRelayCommand(async () =>
        {
            if (!CanViewRepair) return;
            ClusterStatusVm.Deactivate();
            ActiveSection = "repair";
            CurrentPage = RepairProgressVm;
            await RepairProgressVm.ActivateAsync();
        });

        NavigateAuditLogCommand = new AsyncRelayCommand(async () =>
        {
            if (!CanViewAudit) return;
            ClusterStatusVm.Deactivate();
            RepairProgressVm.Deactivate();
            ActiveSection = "audit";
            CurrentPage = AuditLogVm;
            await AuditLogVm.LoadAuditAsync();
        });

        SwitchToUserShellCommand = new RelayCommand(() => _onSwitchToUserShell?.Invoke());

        LogoutCommand = new RelayCommand(() =>
        {
            Dispose();
            _onLogout();
        });

        if (HasAdminPanelAccess)
        {
            _ = AdminPanelVm.LoadDataAsync();
        }
        else if (CanViewAudit)
        {
            _activeSection = "audit";
            _currentPage = AuditLogVm;
            _ = AuditLogVm.LoadAuditAsync();
        }
        else if (CanViewCluster)
        {
            _activeSection = "cluster";
            _currentPage = ClusterStatusVm;
            _ = ClusterStatusVm.ActivateAsync();
        }
    }

    public void Dispose()
    {
        ClusterStatusVm.Dispose();
        RepairProgressVm.Dispose();
    }
}
