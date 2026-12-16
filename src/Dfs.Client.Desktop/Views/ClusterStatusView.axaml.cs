using System;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Client.Desktop.Views;

public partial class ClusterStatusView : UserControl
{
    public ClusterStatusView()
    {
        InitializeComponent();
    }

    private async void OnCopyNodeLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ClusterStatusViewModel vm || vm.SelectedNodeDetail is null || !vm.SelectedNodeDetail.HasLogs)
            return;

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(vm.SelectedNodeDetail.LogsText);
                vm.CopyLogsFeedback = "Đã sao chép!";
            }
        }
        catch (Exception)
        {
            vm.CopyLogsFeedback = "Không thể sao chép";
        }
    }
}