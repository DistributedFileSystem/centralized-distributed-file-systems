using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Core;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly Func<string, IDfsClient>? _clientFactory;
    private IDfsClient _client;
    private string _currentEndpoint = string.Join(",", DfsClientOptions.FromEnvironment().MetadataEndpoints);
    private object _currentPage;
    private string _windowTitle = "StrataFS - Đăng nhập";
    private LoginResponse? _activeLogin;
    private bool _useBackblazeUi;

    public object CurrentPage
    {
        get => _currentPage;
        set
        {
            if (SetProperty(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(IsShowingClassicLoggedInShell));
                OnPropertyChanged(nameof(IsShowingLoginPage));
                OnPropertyChanged(nameof(ShowB2Login));
                OnPropertyChanged(nameof(ShowClassicLogin));
                OnPropertyChanged(nameof(ActiveB2LoginVm));
                OnPropertyChanged(nameof(ActiveClassicLoginVm));
            }
        }
    }

    public string WindowTitle
    {
        get => _windowTitle;
        set => SetProperty(ref _windowTitle, value);
    }

    public bool UseBackblazeUi
    {
        get => _useBackblazeUi;
        set
        {
            if (SetProperty(ref _useBackblazeUi, value))
            {
                OnPropertyChanged(nameof(IsClassicUi));
                OnPropertyChanged(nameof(ShowB2Login));
                OnPropertyChanged(nameof(ShowClassicLogin));
                OnPropertyChanged(nameof(ActiveB2LoginVm));
                OnPropertyChanged(nameof(ActiveClassicLoginVm));
                OnPropertyChanged(nameof(IsShowingClassicLoggedInShell));
            }
        }
    }

    public bool IsClassicUi => !_useBackblazeUi;
    public bool IsShowingLoginPage => ReferenceEquals(_currentPage, LoginVm);
    public bool ShowB2Login => IsShowingLoginPage && _useBackblazeUi;
    public bool ShowClassicLogin => IsShowingLoginPage && !_useBackblazeUi;
    public LoginViewModel? ActiveB2LoginVm => ShowB2Login ? LoginVm : null;
    public LoginViewModel? ActiveClassicLoginVm => ShowClassicLogin ? LoginVm : null;
    public bool IsShowingClassicLoggedInShell => !IsShowingLoginPage && !_useBackblazeUi;

    public LoginViewModel LoginVm { get; }

    public ICommand SwitchToBackblazeUiCommand { get; }
    public ICommand SwitchToClassicUiCommand { get; }

    public MainViewModel(IDfsClient client, Func<string, IDfsClient>? clientFactory = null, bool useBackblazeUi = false)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _clientFactory = clientFactory;
        _useBackblazeUi = useBackblazeUi;
        _windowTitle = useBackblazeUi ? "StrataFS - Đăng nhập" : "StrataFS - Đăng nhập";
        LoginVm = new LoginViewModel(_client, OnLoginSuccess, ResolveClientForEndpoint);
        _currentPage = LoginVm;

        SwitchToBackblazeUiCommand = new RelayCommand(() => SetUiStyle(true));
        SwitchToClassicUiCommand = new RelayCommand(() => SetUiStyle(false));
        LoginVm.SwitchToEnterpriseUiCommand = SwitchToBackblazeUiCommand;
        LoginVm.SwitchToClassicUiCommand = SwitchToClassicUiCommand;
    }

    public void SetUiStyle(bool useBackblazeUi)
    {
        if (UseBackblazeUi == useBackblazeUi) return;
        UseBackblazeUi = useBackblazeUi;

        if (_activeLogin is not null)
        {
            if (useBackblazeUi)
            {
                OpenBackblazeEnterpriseShell(_activeLogin);
            }
            else
            {
                var (_, _, _, _, isAdminOrAuditor) = EvaluateRoleAccess(_activeLogin);
                if (isAdminOrAuditor) OpenAdminShell(_activeLogin);
                else OpenUserShell(_activeLogin);
            }
        }
        else
        {
            WindowTitle = useBackblazeUi
                ? "StrataFS - Đăng nhập"
                : "StrataFS - Đăng nhập";
        }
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
        if (UseBackblazeUi)
        {
            var initialSection = targetMode == "admin" ? "orgs" : "files";
            OpenBackblazeEnterpriseShell(response, initialSection);
            return;
        }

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

    private void OpenBackblazeEnterpriseShell(LoginResponse response, string initialSection = "files")
    {
        DisposeCurrentPageIfDisposable();
        var (hasAdminPanelAccess, canManageRoles, canViewAudit, canViewCluster, isAdminOrAuditor) = EvaluateRoleAccess(response);
        var isSystemAdmin = response.SystemRoles.Contains(BuiltInRoles.Admin);
        var roleBadge = isSystemAdmin || (hasAdminPanelAccess && (canViewCluster || canViewAudit))
            ? "SYSTEM ADMIN"
            : hasAdminPanelAccess
                ? "QUẢN TRỊ QUYỀN"
                : (response.SystemRoles.Contains(BuiltInRoles.InfraAdmin) || response.Permissions.Contains(Permission.ClusterManage))
                    ? "QUẢN TRỊ HẠ TẦNG"
                    : (response.SystemRoles.Contains(BuiltInRoles.Auditor) || isAdminOrAuditor ? "KIỂM TOÁN" : "THÀNH VIÊN");

        var shell = new B2EnterpriseShellViewModel(
            _client,
            response.User,
            ExecuteLogout,
            onSwitchToClassicUi: () => SetUiStyle(false),
            endpointDisplay: _currentEndpoint,
            roleBadgeText: roleBadge,
            isSystemAdmin: isSystemAdmin,
            hasAdminPanelAccess: hasAdminPanelAccess,
            canManageRoles: canManageRoles,
            canViewCluster: canViewCluster,
            canViewAudit: canViewAudit,
            initialSection: initialSection);

        CurrentPage = shell;
        WindowTitle = $"StrataFS Console — [{response.User.Username}]";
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
        WindowTitle = $"StrataFS - Quản trị hệ thống [{response.User.Username}]";
    }

    private void OpenUserShell(LoginResponse response)
    {
        DisposeCurrentPageIfDisposable();
        var (hasAdminPanelAccess, _, _, _, isAdminOrAuditor) = EvaluateRoleAccess(response);
        var isSystemAdmin = response.SystemRoles.Contains(BuiltInRoles.Admin);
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
                : null);
        CurrentPage = userShell;
        WindowTitle = $"StrataFS - Không gian tệp [{response.User.Username}]";
    }

    private void DisposeCurrentPageIfDisposable()
    {
        if (_currentPage is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private Task _pendingLogoutTask = Task.CompletedTask;

    internal Task PendingLogoutTask => _pendingLogoutTask;

    private void ExecuteLogout() => _pendingLogoutTask = ExecuteLogoutAsync();

    private async Task ExecuteLogoutAsync()
    {
        LoginVm.IsBusy = true;
        var previousPage = _currentPage;
        _activeLogin = null;
        LoginVm.ResetForLogout();
        CurrentPage = LoginVm;
        WindowTitle = UseBackblazeUi ? "StrataFS - Đăng nhập" : "StrataFS - Đăng nhập";

        if (previousPage is IDisposable disposable)
        {
            disposable.Dispose();
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var logoutTask = _client.LogoutAsync(timeoutCts.Token);
            var completed = await Task.WhenAny(logoutTask, Task.Delay(TimeSpan.FromSeconds(3), timeoutCts.Token));
            if (completed == logoutTask)
            {
                await logoutTask;
            }
            else
            {
                timeoutCts.Cancel();
            }
        }
        catch
        {
            // Ignore logout exceptions or timeouts in UI
        }
        finally
        {
            LoginVm.IsBusy = false;
        }
    }
}
