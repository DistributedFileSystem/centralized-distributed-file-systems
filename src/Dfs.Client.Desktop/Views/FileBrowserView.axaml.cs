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

        vm.PickSaveFilePathAsync = async suggestedFileName =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider == null)
            {
                return null;
            }

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Chọn vị trí lưu tệp tải xuống",
                SuggestedFileName = suggestedFileName
            });

            return file?.TryGetLocalPath();
        };
    }
}
