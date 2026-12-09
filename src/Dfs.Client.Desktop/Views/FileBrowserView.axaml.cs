using System;
using Avalonia.Controls;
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
}
