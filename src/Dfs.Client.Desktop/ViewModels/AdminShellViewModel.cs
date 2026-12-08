using System;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class AdminShellViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private object _currentPage;
    private string _activeSection = "users";

    public UserRef CurrentUser { get; }

    public AdminPanelViewModel AdminPanelVm { get; }
    public ClusterStatusViewModel ClusterStatusVm { get; }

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
                OnPropertyChanged(nameof(GrantsButtonBackground));
                OnPropertyChanged(nameof(RolesButtonBackground));
                OnPropertyChanged(nameof(ClusterButtonBackground));
            }
        }
    }

    public string UsersButtonBackground => _activeSection == "users" ? "#7C3AED" : "Transparent";
    public string GroupsButtonBackground => _activeSection == "groups" ? "#7C3AED" : "Transparent";
    public string GrantsButtonBackground => _activeSection == "grants" ? "#7C3AED" : "Transparent";
    public string RolesButtonBackground => _activeSection == "roles" ? "#7C3AED" : "Transparent";
    public string ClusterButtonBackground => _activeSection == "cluster" ? "#7C3AED" : "Transparent";

    public ICommand NavigateUsersCommand { get; }
    public ICommand NavigateGroupsCommand { get; }
    public ICommand NavigateGrantsCommand { get; }
    public ICommand NavigateRolesCommand { get; }
    public ICommand NavigateClusterCommand { get; }
    public ICommand LogoutCommand { get; }

    public AdminShellViewModel(IDfsClient client, UserRef user, Action onLogout, bool canManageRoles = true)
    {
        _client = client;
        CurrentUser = user;
        _onLogout = onLogout;

        AdminPanelVm = new AdminPanelViewModel(_client, canManageRoles);
        ClusterStatusVm = new ClusterStatusViewModel(_client);
        _currentPage = AdminPanelVm;

        NavigateUsersCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            ActiveSection = "users";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 0;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateGroupsCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            ActiveSection = "groups";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 1;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateGrantsCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            ActiveSection = "grants";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 2;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateRolesCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            ActiveSection = "roles";
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 3;
            if (!AdminPanelVm.RoleEditorVm.HasUnsavedChanges)
            {
                await AdminPanelVm.RoleEditorVm.LoadRolesAsync();
            }
        });

        NavigateClusterCommand = new RelayCommand(async () =>
        {
            ActiveSection = "cluster";
            CurrentPage = ClusterStatusVm;
            await ClusterStatusVm.ActivateAsync();
        });

        LogoutCommand = new RelayCommand(() =>
        {
            ClusterStatusVm.Dispose();
            _onLogout();
        });

        _ = AdminPanelVm.LoadDataAsync();
    }
}
