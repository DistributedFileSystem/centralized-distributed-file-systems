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
    private LoginResponse? _activeLogin;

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
        _activeLogin = response;
        var (_, _, _, _, isAdminOrAuditor) = EvaluateRoleAccess(response);
        var openAdmin = isAdminOrAuditor && (targetMode == "admin" || targetMode == "auto");

        if (openAdmin)
        {
            OpenAdminShell(response);
        }
        else
        {
            OpenUserShell(response);
        }
    }

    private static (bool HasAdminPanelAccess, bool CanManageRoles, bool CanViewAudit, bool CanViewCluster, bool IsAdminOrAuditor)
        EvaluateRoleAccess(LoginResponse response)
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
        return (hasAdminPanelAccess, canManageRoles, canViewAudit, canViewCluster, isAdminOrAuditor);
    }

    private void OpenAdminShell(LoginResponse response)
    {
        DisposeCurrentPageIfDisposable();
        var (hasAdminPanelAccess, canManageRoles, canViewAudit, canViewCluster, _) = EvaluateRoleAccess(response);
        var adminShell = new AdminShellViewModel(
            _client,
            response.User,
            ExecuteLogout,
            canManageRoles: canManageRoles,
            canViewAudit: canViewAudit,
            canViewCluster: canViewCluster,
            hasAdminPanelAccess: hasAdminPanelAccess,
            onSwitchToUserShell: () =>
            {
                if (_activeLogin is not null)
                {
                    OpenUserShell(_activeLogin);
                }
            });
        CurrentPage = adminShell;
        WindowTitle = $"Centralized DFS - Quản trị hệ thống [{response.User.Username}]";
    }

    private void OpenUserShell(LoginResponse response)
    {
        DisposeCurrentPageIfDisposable();
        var (hasAdminPanelAccess, _, canViewAudit, canViewCluster, isAdminOrAuditor) = EvaluateRoleAccess(response);
        var isSystemAdmin = response.SystemRoles.Contains(BuiltInRoles.Admin);
        var canInspectInfrastructure = isSystemAdmin || hasAdminPanelAccess || canViewCluster || isAdminOrAuditor;
        var roleBadge = isSystemAdmin || hasAdminPanelAccess
            ? "SYSTEM ADMIN (root)"
            : (response.SystemRoles.Contains(BuiltInRoles.Auditor) || isAdminOrAuditor ? "AUDITOR" : "USER");

        var userShell = new UserShellViewModel(
            _client,
            response.User,
            ExecuteLogout,
            isSystemAdmin: isSystemAdmin,
            roleBadgeText: roleBadge,
            canSwitchToAdmin: isAdminOrAuditor,
            onSwitchToAdminShell: isAdminOrAuditor
                ? () =>
                {
                    if (_activeLogin is not null)
                    {
                        OpenAdminShell(_activeLogin);
                    }
                }
                : null,
            canInspectInfrastructure: canInspectInfrastructure);
        CurrentPage = userShell;
        WindowTitle = $"Centralized DFS - Không gian tệp [{response.User.Username}]";
    }

    private void DisposeCurrentPageIfDisposable()
    {
        if (_currentPage is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private async void ExecuteLogout()
    {
        DisposeCurrentPageIfDisposable();
        _activeLogin = null;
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
