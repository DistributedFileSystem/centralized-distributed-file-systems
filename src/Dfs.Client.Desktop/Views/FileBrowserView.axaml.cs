using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Dfs.Client.Desktop.Models;
using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Client.Desktop.Views;

public partial class FileBrowserView : UserControl
{
    private static readonly DataFormat<string> DfsItemPathFormat =
        DataFormat.CreateStringApplicationFormat("dfs-item-path");

    private Point? _dragStartPoint;
    private PointerPressedEventArgs? _dragPressedArgs;
    private UiFileItem? _dragCandidate;

    public FileBrowserView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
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
        catch (Exception ex)
        {
            vm.SetUploadLocalPath(null, $"Lỗi chọn tệp: {ex.Message}");
        }
    }

    private void OnFileRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: UiFileItem item } && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = e.GetPosition(this);
            _dragPressedArgs = e;
            _dragCandidate = item;
        }
    }

    private async void OnFileRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStartPoint is null || _dragPressedArgs is null || _dragCandidate is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = null;
            _dragPressedArgs = null;
            _dragCandidate = null;
            return;
        }

        var current = e.GetPosition(this);
        var delta = current - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6)
        {
            return;
        }

        var itemToDrag = _dragCandidate;
        var pressedArgs = _dragPressedArgs;
        _dragStartPoint = null;
        _dragPressedArgs = null;
        _dragCandidate = null;

        try
        {
            var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DfsItemPathFormat, itemToDrag.Path));
        await DragDrop.DoDragDropAsync(pressedArgs, data, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            if (DataContext is FileBrowserViewModel vm)
            {
                vm.ReportUiError($"Lỗi kéo thả tệp: {ex.Message}");
            }
        }
    }

    private void OnFileRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragStartPoint = null;
        _dragPressedArgs = null;
        _dragCandidate = null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DfsItemPathFormat))
        {
            e.DragEffects = ResolveDropFolderPath(e.Source) is not null
                ? DragDropEffects.Move
                : DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not FileBrowserViewModel vm)
        {
            return;
        }

        try
        {
            if (e.DataTransfer.Contains(DfsItemPathFormat))
        {
            var draggedPath = e.DataTransfer.TryGetValue(DfsItemPathFormat);
            var draggedItem = vm.Items.FirstOrDefault(i =>
                string.Equals(i.Path, draggedPath, StringComparison.OrdinalIgnoreCase));
            var destFolder = ResolveDropFolderPath(e.Source);
            if (draggedItem is not null && !string.IsNullOrWhiteSpace(destFolder))
            {
                await vm.MoveItemToFolderAsync(draggedItem, destFolder);
                e.Handled = true;
            }
            return;
        }

        var droppedFiles = e.DataTransfer.TryGetFiles();
        if (droppedFiles is not null)
        {
            var paths = droppedFiles
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToList();
            if (paths.Count > 0)
            {
                vm.UploadDroppedFiles(paths);
                e.Handled = true;
            }
        }
        }
        catch (Exception ex)
        {
            vm.ReportUiError($"Lỗi thả tệp: {ex.Message}");
        }
    }

    private static string? ResolveDropFolderPath(object? source)
    {
        var current = source as StyledElement;
        while (current is not null)
        {
            if (current.DataContext is UiDirectoryNode dirNode)
            {
                return dirNode.FullPath;
            }

            if (current.DataContext is UiBreadcrumbItem breadcrumb)
            {
                return breadcrumb.FullPath;
            }

            if (current.DataContext is UiFileItem fileItem && fileItem.IsFolder)
            {
                return fileItem.Path;
            }

            current = current.Parent;
        }

        return null;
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
