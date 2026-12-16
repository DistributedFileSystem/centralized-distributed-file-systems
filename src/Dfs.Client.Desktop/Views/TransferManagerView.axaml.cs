using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Client.Desktop.Views;

public partial class TransferManagerView : UserControl
{
    public TransferManagerView()
    {
        InitializeComponent();
    }

    private async void OnBrowseUploadFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TransferManagerViewModel vm) return;

        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider == null)
            {
                vm.SetUploadLocalPath(null, "Trình chọn tệp hệ thống không khả dụng.");
                return;
            }

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Chọn tệp cục bộ để tải lên DFS",
                AllowMultiple = false
            });

            if (files.Count == 0) return;

            var localPath = files[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(localPath))
            {
                vm.SetUploadLocalPath(null, "Không thể truy xuất đường dẫn tệp cục bộ đã chọn.");
                return;
            }

            vm.SetUploadLocalPath(localPath);
        }
        catch (Exception ex)
        {
            vm.SetUploadLocalPath(null, $"Lỗi chọn tệp: {ex.Message}");
        }
    }
}
