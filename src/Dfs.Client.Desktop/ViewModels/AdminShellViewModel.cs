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

    public UserRef CurrentUser { get; }

    public AdminPanelViewModel AdminPanelVm { get; }
    public ClusterStatusViewModel ClusterStatusVm { get; }

    public object CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public ICommand NavigateUsersCommand { get; }
    public ICommand NavigateGroupsCommand { get; }
    public ICommand NavigateGrantsCommand { get; }
    public ICommand NavigateClusterCommand { get; }
    public ICommand LogoutCommand { get; }

    public AdminShellViewModel(IDfsClient client, UserRef user, Action onLogout)
    {
        _client = client;
        CurrentUser = user;
        _onLogout = onLogout;

        AdminPanelVm = new AdminPanelViewModel(_client);
        ClusterStatusVm = new ClusterStatusViewModel(_client);
        _currentPage = AdminPanelVm;

        NavigateUsersCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 0;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateGroupsCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 1;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateGrantsCommand = new RelayCommand(async () =>
        {
            ClusterStatusVm.Deactivate();
            CurrentPage = AdminPanelVm;
            AdminPanelVm.SelectedTabIndex = 2;
            await AdminPanelVm.LoadDataAsync();
        });

        NavigateClusterCommand = new RelayCommand(async () =>
        {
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
