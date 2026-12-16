using System;
using System.Threading.Tasks;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Fakes;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Xunit;

namespace Dfs.Tests.Client;

public class LoginViewModelTests
{
    private readonly FakeDfsClient _fakeClient = new();

    private LoginViewModel CreateViewModel(Action<LoginResponse, string>? onLoginSuccess = null)
        => new(_fakeClient, onLoginSuccess ?? ((_, _) => { }));

    [Fact]
    public void Constructor_DefaultValues_ArePopulated()
    {
        var vm = CreateViewModel();

        Assert.False(string.IsNullOrEmpty(vm.Username));
        Assert.False(string.IsNullOrEmpty(vm.Password));
        Assert.Equal("127.0.0.1:7000", vm.Endpoint);
        Assert.False(vm.IsBusy);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void ClearingFields_AllowsEmptyOrNull_AndRetainsRetypedValues()
    {
        var vm = CreateViewModel();

        // Step 1: Clear username and password
        vm.Username = "";
        vm.Password = "";
        Assert.Equal("", vm.Username);
        Assert.Equal("", vm.Password);

        // Step 2: Clear to null (as Avalonia TextBox may emit on delete)
        vm.Username = null;
        vm.Password = null;
        Assert.Null(vm.Username);
        Assert.Null(vm.Password);

        // Step 3: Type new values
        vm.Username = "alice";
        vm.Password = "newsecret456";

        Assert.Equal("alice", vm.Username);
        Assert.Equal("newsecret456", vm.Password);
    }

    [Fact]
    public void PropertyChanged_FiresWhenFieldsChange()
    {
        var vm = CreateViewModel();
        string? changedProperty = null;
        vm.PropertyChanged += (_, e) => changedProperty = e.PropertyName;

        vm.Username = "bob";
        Assert.Equal(nameof(vm.Username), changedProperty);

        vm.Password = "secret";
        Assert.Equal(nameof(vm.Password), changedProperty);

        vm.Endpoint = "192.168.10.11:7000";
        Assert.Equal(nameof(vm.Endpoint), changedProperty);
    }

    [Fact]
    public async Task Login_WhenUsernameCleared_ShowsValidationError()
    {
        var vm = CreateViewModel();
        vm.Username = "";
        vm.Password = "demo";

        vm.LoginCommand.Execute(null);
        await ((AsyncRelayCommand)vm.LoginCommand).LastExecution;

        Assert.True(vm.HasError);
        Assert.Equal("Vui lòng nhập tên đăng nhập.", vm.ErrorMessage);
    }

    [Fact]
    public async Task Login_WhenPasswordCleared_ShowsValidationError()
    {
        var vm = CreateViewModel();
        vm.Username = "demo";
        vm.Password = "";

        vm.LoginCommand.Execute(null);
        await ((AsyncRelayCommand)vm.LoginCommand).LastExecution;

        Assert.True(vm.HasError);
        Assert.Equal("Vui lòng nhập mật khẩu.", vm.ErrorMessage);
    }

    [Fact]
    public async Task Login_WhenRetypedWithValidCredentials_Succeeds()
    {
        LoginResponse? successResponse = null;
        string? routedMode = null;
        var vm = CreateViewModel((resp, mode) =>
        {
            successResponse = resp;
            routedMode = mode;
        });

        // Clear and retype credentials
        vm.Username = "";
        vm.Password = "";
        vm.Username = "demo";
        vm.Password = "demo";

        vm.LoginCommand.Execute(null);
        await ((AsyncRelayCommand)vm.LoginCommand).LastExecution;

        Assert.NotNull(successResponse);
        Assert.Equal("demo", successResponse.User.Username);
        Assert.Equal("auto", routedMode);
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task Login_WithInvalidCredentials_ShowsCleanUnauthorizedMessage()
    {
        var vm = CreateViewModel();
        vm.Username = "demo";
        vm.Password = "wrong-password";

        vm.LoginCommand.Execute(null);
        await ((AsyncRelayCommand)vm.LoginCommand).LastExecution;

        Assert.True(vm.HasError);
        Assert.Equal("Tên đăng nhập hoặc mật khẩu không chính xác.", vm.ErrorMessage);
    }

    [Fact]
    public void ResetForLogout_ClearsSensitiveState()
    {
        var vm = CreateViewModel();
        vm.Username = "alice";
        vm.Password = "secret123";
        vm.IsPasswordRevealed = true;
        vm.ErrorMessage = "Some error";

        vm.ResetForLogout();

        Assert.Equal("", vm.Username);
        Assert.Equal("", vm.Password);
        Assert.False(vm.IsPasswordRevealed);
        Assert.Equal("", vm.ErrorMessage);
    }

    [Fact]
    public void UserShell_ActiveTab_UpdatesSidebarHighlightBackgrounds()
    {
        var shell = new UserShellViewModel(_fakeClient, new UserRef("u-1", "alice"), () => { });

        Assert.True(shell.IsFilesTab);
        Assert.Equal("#0284C7", shell.FilesButtonBackground);
        Assert.Equal("Transparent", shell.TransfersButtonBackground);

        shell.NavigateTransfersCommand.Execute(null);

        Assert.True(shell.IsTransfersTab);
        Assert.Equal("Transparent", shell.FilesButtonBackground);
        Assert.Equal("#0284C7", shell.TransfersButtonBackground);
    }

    [Fact]
    public async Task MainViewModel_AdminCanSwitchBetweenAdminShellAndUserShell_WithoutLogout()
    {
        using var mainVm = new MainViewModel(_fakeClient);
        mainVm.LoginVm.Username = "demo";
        mainVm.LoginVm.Password = "demo";

        await ((AsyncRelayCommand)mainVm.LoginVm.LoginCommand).ExecuteAsync(null);
        var adminShell = Assert.IsType<AdminShellViewModel>(mainVm.CurrentPage);
        Assert.True(adminShell.CanSwitchToUserShell);

        adminShell.SwitchToUserShellCommand.Execute(null);
        var userShell = Assert.IsType<UserShellViewModel>(mainVm.CurrentPage);
        Assert.True(userShell.IsSystemAdmin);
        Assert.Equal("SYSTEM ADMIN (root)", userShell.RoleBadgeText);
        Assert.True(userShell.CanSwitchToAdmin);

        userShell.SwitchToAdminCommand.Execute(null);
        Assert.IsType<AdminShellViewModel>(mainVm.CurrentPage);
    }

    [Fact]
    public void FileBrowserViewModel_LocksNavigateUp_AtWorkspaceRoots_ForRegularUser()
    {
        var user = new UserRef("u-1", "alice");
        var fb = new FileBrowserViewModel(_fakeClient, user, isSystemAdmin: false);

        fb.CurrentPath = "/home/alice";
        Assert.False(fb.CanNavigateUp);

        fb.CurrentPath = "/home/alice/docs";
        Assert.True(fb.CanNavigateUp);

        fb.CurrentPath = "/home/bob";
        Assert.False(fb.CanNavigateUp);

        fb.CurrentPath = "/groups/g-team-a";
        Assert.False(fb.CanNavigateUp);

        fb.CurrentPath = "/groups/g-team-a/reports";
        Assert.True(fb.CanNavigateUp);
    }
}
