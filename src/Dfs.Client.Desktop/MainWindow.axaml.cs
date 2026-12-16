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

        System.Windows.Input.ICommand? cmd = (ctrl, shift, e.Key) switch
        {
            (true, false, Key.D1) or (false, false, Key.F1) => b2.NavigateFilesCommand,
            (true, false, Key.D2) or (false, false, Key.F2) => b2.NavigateSharedCommand,
            (true, false, Key.D3) or (false, false, Key.F3) => b2.NavigateTransfersCommand,
            (true, false, Key.D4) or (false, false, Key.F4) => b2.NavigateOrgsCommand,
            (true, false, Key.D5) or (false, false, Key.F5) => b2.NavigateUsersCommand,
            (true, false, Key.D6) or (false, false, Key.F6) => b2.NavigateGroupsCommand,
            (true, false, Key.D7) or (false, false, Key.F7) => b2.NavigateGrantsCommand,
            (true, false, Key.D8) or (false, false, Key.F8) => b2.NavigateRolesCommand,
            (true, false, Key.D9) or (false, false, Key.F9) => b2.NavigateClusterCommand,
            (true, false, Key.D0) or (false, false, Key.F10) => b2.NavigateAuditCommand,
            (true, true, Key.U) or (false, false, Key.F11) => b2.SwitchToClassicUiCommand,
            (true, true, Key.Q) or (false, false, Key.F12) => b2.LogoutCommand,
            _ => null
        };

        if (cmd is not null && cmd.CanExecute(null))
        {
            cmd.Execute(null);
            e.Handled = true;
        }
    }
}
