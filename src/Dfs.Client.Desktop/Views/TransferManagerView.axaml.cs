using System.Linq;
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

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null)
        {
            vm.SetUploadLocalPath(null, "Trình chọn tệp hệ thống không khả dụng.");
            return;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Chọn một hoặc nhiều tệp cục bộ để tải lên DFS",
            AllowMultiple = true
        });

        if (files.Count == 0) return;

        var localPaths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (localPaths.Count == 0)
        {
            vm.SetUploadLocalFiles([], "Không thể truy xuất đường dẫn tệp cục bộ đã chọn.");
            return;
        }

        vm.SetUploadLocalFiles(localPaths);
    }
}

