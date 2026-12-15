using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Client.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel mainVm) return;
        if (mainVm.CurrentPage is not B2EnterpriseShellViewModel b2) return;

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (!ctrl) return;

        System.Windows.Input.ICommand? cmd = (shift, e.Key) switch
        {
            (false, Key.D1) => b2.NavigateFilesCommand,
            (false, Key.D2) => b2.NavigateSharedCommand,
            (false, Key.D3) => b2.NavigateTransfersCommand,
            (false, Key.D4) => b2.NavigateOrgsCommand,
            (false, Key.D5) => b2.NavigateUsersCommand,
            (false, Key.D6) => b2.NavigateGroupsCommand,
            (false, Key.D7) => b2.NavigateGrantsCommand,
            (false, Key.D8) => b2.NavigateRolesCommand,
            (false, Key.D9) => b2.NavigateClusterCommand,
            (false, Key.D0) => b2.NavigateAuditCommand,
            (true, Key.U) => b2.SwitchToClassicUiCommand,
            (true, Key.Q) => b2.LogoutCommand,
            _ => null
        };

        if (cmd is not null && cmd.CanExecute(null))
        {
            cmd.Execute(null);
            e.Handled = true;
        }
    }
}
