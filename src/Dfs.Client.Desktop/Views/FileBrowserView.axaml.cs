using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Client.Desktop.Views;

public partial class FileBrowserView : UserControl
{
    public FileBrowserView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not FileBrowserViewModel vm)
        {
            return;
        }

        vm.PickSaveFileAsync = async suggestedFileName =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider == null)
            {
                return new SaveFilePickResult(false, null, "Môi trường hiện tại không hỗ trợ hộp thoại chọn vị trí lưu tệp.");
            }

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Chọn vị trí lưu tệp tải xuống",
                SuggestedFileName = suggestedFileName
            });

            if (file == null)
            {
                return new SaveFilePickResult(true, null);
            }

            var localPath = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(localPath))
            {
                return new SaveFilePickResult(false, null, "Không thể lấy đường dẫn tệp cục bộ từ vị trí đã chọn.");
            }

            return new SaveFilePickResult(false, localPath);
        };
    }

    private async void OnBrowseUploadFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileBrowserViewModel vm) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null)
        {
            vm.SetUploadLocalPath(null, "Trình chọn tệp hệ thống không khả dụng.");
            return;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Chọn tệp để tải lên",
            AllowMultiple = false
        });

        if (files.Count == 0) return;

        var localPath = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
        {
            vm.SetUploadLocalPath(null, "Không thể lấy đường dẫn tệp cục bộ đã chọn.");
            return;
        }

        vm.SetUploadLocalPath(localPath);
    }

    private void OnFileListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not FileBrowserViewModel vm || vm.SelectedItem is null)
        {
            return;
        }

        if (vm.OpenItemCommand.CanExecute(vm.SelectedItem))
        {
            vm.OpenItemCommand.Execute(vm.SelectedItem);
        }
    }

    private void OnManualPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FileBrowserViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (vm.TogglePathEditModeCommand.CanExecute(null))
            {
                vm.TogglePathEditModeCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.IsManualPathMode = false;
            e.Handled = true;
        }
    }
}
