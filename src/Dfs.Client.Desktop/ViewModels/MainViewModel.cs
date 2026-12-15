using System;
using System.Linq;
using System.Threading.Tasks;
using Dfs.Client.Core;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly Func<string, IDfsClient>? _clientFactory;
    private IDfsClient _client;
    private string _currentEndpoint = DfsClientOptions.FromEnvironment().MetadataEndpoints.FirstOrDefault() ?? DfsClientOptions.DefaultEndpoint;
    private object _currentPage;
    private string _windowTitle = "Centralized DFS - Đăng nhập";

    public object CurrentPage
    {
        get => _currentPage;
        set => SetProperty(ref _currentPage, value);
    }

    public string WindowTitle
    {
        get => _windowTitle;
        set => SetProperty(ref _windowTitle, value);
    }

    public LoginViewModel LoginVm { get; }

    public MainViewModel(IDfsClient client, Func<string, IDfsClient>? clientFactory = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _clientFactory = clientFactory;
        LoginVm = new LoginViewModel(_client, OnLoginSuccess, ResolveClientForEndpoint);
        _currentPage = LoginVm;
    }

    private IDfsClient ResolveClientForEndpoint(string endpoint)
    {
        if (_clientFactory is null || string.Equals(endpoint, _currentEndpoint, StringComparison.Ordinal))
        {
            return _client;
        }

        var nextClient = _clientFactory(endpoint);
        if (_client is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _client = nextClient;
        _currentEndpoint = endpoint;
        return _client;
    }

    public void Dispose()
    {
        if (_currentPage is IDisposable currentDisposable)
        {
            currentDisposable.Dispose();
        }

        if (_client is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void OnLoginSuccess(LoginResponse response, string targetMode)
    {
        var hasAdminPanelAccess = response.SystemRoles.Contains(BuiltInRoles.Admin)
            || response.Permissions.Contains(Permission.UserManage)
            || response.Permissions.Contains(Permission.GroupManage)
            || response.Permissions.Contains(Permission.RoleManage);
        var canManageRoles = response.Permissions.Contains(Permission.RoleManage);
        var canViewAudit = response.Permissions.Contains(Permission.AuditView);
        var canViewCluster = response.Permissions.Contains(Permission.ClusterView);
        var isAdminOrAuditor = hasAdminPanelAccess
            || response.SystemRoles.Contains(BuiltInRoles.Auditor)
            || canViewAudit
            || canViewCluster;

        var openAdmin = isAdminOrAuditor && (targetMode == "admin" || targetMode == "auto");

        if (openAdmin)
        {
            var adminShell = new AdminShellViewModel(
                _client,
                response.User,
                ExecuteLogout,
                canManageRoles: canManageRoles,
                canViewAudit: canViewAudit,
                canViewCluster: canViewCluster,
                hasAdminPanelAccess: hasAdminPanelAccess);
            CurrentPage = adminShell;
            WindowTitle = $"Centralized DFS - Admin Control Panel [{response.User.Username}]";
        }
        else
        {
            var userShell = new UserShellViewModel(_client, response.User, ExecuteLogout);
            CurrentPage = userShell;
            WindowTitle = $"Centralized DFS - User Client [{response.User.Username}]";
        }
    }

    private async void ExecuteLogout()
    {
        try
        {
            await _client.LogoutAsync();
        }
        catch
        {
            // Ignore logout exceptions in UI
        }

        LoginVm.ResetForLogout();
        CurrentPage = LoginVm;
        WindowTitle = "Centralized DFS - Đăng nhập";
    }
}
