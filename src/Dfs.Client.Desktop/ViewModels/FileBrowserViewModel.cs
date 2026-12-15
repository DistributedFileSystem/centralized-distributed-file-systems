using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Dfs.Shared.Security;

namespace Dfs.Client.Desktop.ViewModels;

public sealed record SaveFilePickResult(bool Cancelled, string? LocalPath, string? ErrorMessage = null);

public sealed class FileBrowserViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private string _workspaceRootPath = "/";
    private bool _isAdminWorkspace = true;
    private bool _isSharedMode;
    private string? _activeSharedRootPath;
    private string _currentPath = "/";
    private UiFileItem? _selectedItem;
    private string _statusText = "";
    private bool _isLoading;
    private long _navigationGeneration;
    private string _searchQuery = "";
    private bool _isManualPathMode;

    // Share folder dialog states
    private bool _isShareDialogOpen;
    private string _shareTargetPath = "";
    private UiShareTargetOption? _selectedShareTarget;
    private UiShareRoleOption? _selectedShareRole;
    private string _shareStatusMessage = "";
    private bool _shareStatusIsError;

    // Notification banner
    private string _notificationMessage = "";
    private bool _notificationIsError;

    // Dialog states
    private bool _isCreateFolderDialogOpen;
    private string _newFolderName = "";

    private bool _isRenameDialogOpen;
    private string _renameNewName = "";

    private bool _isDeleteDialogOpen;
    private string _deletePromptMessage = "";

    private bool _isMoveDialogOpen;
    private string _moveTargetPath = "";

    private bool _isPropertiesDialogOpen;
    private bool _isVersionHistoryDialogOpen;
    private VersionHistoryViewModel? _versionHistoryVm;
    private bool _isReplicationStatusDialogOpen;
    private ReplicationStatusViewModel? _replicationStatusVm;

    public ObservableCollection<UiFileItem> Items { get; } = [];
    public ObservableCollection<UiDirectoryNode> RootNodes { get; } = [];
    public ObservableCollection<UiBreadcrumbItem> Breadcrumbs { get; } = [];
    public ObservableCollection<UiShareTargetOption> ShareTargetOptions { get; } = [];
    public ObservableCollection<UiShareRoleOption> ShareRoleOptions { get; } =
    [
        new(BuiltInRoles.ViewerId, "Viewer (Chỉ xem)"),
        new(BuiltInRoles.EditorId, "Editor (Đọc / Ghi / Sửa / Xóa tệp con)"),
        new(BuiltInRoles.OwnerId, "Owner (Toàn quyền + Chia sẻ)"),
    ];
    public ObservableCollection<UiShareGrantItem> ShareGrants { get; } = [];

    public string WorkspaceRootPath
    {
        get => _workspaceRootPath;
        private set
        {
            if (SetProperty(ref _workspaceRootPath, value))
            {
                OnPropertyChanged(nameof(CanNavigateUp));
            }
        }
    }

    public bool IsSharedMode
    {
        get => _isSharedMode;
        private set
        {
            if (SetProperty(ref _isSharedMode, value))
            {
                OnPropertyChanged(nameof(IsWorkspaceMode));
                OnPropertyChanged(nameof(IsViewingSharedRoot));
                OnPropertyChanged(nameof(CanNavigateUp));
                OnPropertyChanged(nameof(CanShare));
                OnPropertyChanged(nameof(CanCreateFolderHere));
            }
        }
    }

    public bool IsWorkspaceMode => !_isSharedMode;
    public bool IsViewingSharedRoot => _isSharedMode && _activeSharedRootPath is null;

    public string CurrentPath
    {
        get => _currentPath;
        set
        {
            if (SetProperty(ref _currentPath, value))
            {
                RebuildBreadcrumbs(value);
                OnPropertyChanged(nameof(CanNavigateUp));
            }
        }
    }

    public UiFileItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            SetProperty(ref _selectedItem, value);
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanDeleteOrRename));
            OnPropertyChanged(nameof(CanDownload));
            OnPropertyChanged(nameof(CanOpenVersionHistory));
            OnPropertyChanged(nameof(CanOpenReplicationStatus));
            OnPropertyChanged(nameof(CanShare));
        }
    }

    public bool HasSelection => _selectedItem != null;
    public bool CanDeleteOrRename => _selectedItem != null && !IsLoading && !IsViewingSharedRoot;
    public bool CanDownload => _selectedItem != null && !_selectedItem.IsFolder;
    public bool CanOpenVersionHistory => _selectedItem != null && !_selectedItem.IsFolder;
    public bool CanOpenReplicationStatus => _selectedItem != null && !_selectedItem.IsFolder;
    public bool CanShare => _selectedItem != null && !IsLoading && !IsViewingSharedRoot;
    public bool CanCreateFolderHere => !IsLoading && !IsViewingSharedRoot;
    public bool CanNavigateUp
    {
        get
        {
            if (IsLoading) return false;
            if (_isSharedMode)
            {
                return _activeSharedRootPath is not null;
            }
            return !string.Equals(_currentPath, _workspaceRootPath, StringComparison.Ordinal);
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                OnPropertyChanged(nameof(FilteredItems));
                OnPropertyChanged(nameof(HasItems));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public bool IsManualPathMode
    {
        get => _isManualPathMode;
        set => SetProperty(ref _isManualPathMode, value);
    }

    public IEnumerable<UiFileItem> FilteredItems
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_searchQuery)) return Items;
            return Items.Where(i => i.Name.Contains(_searchQuery.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool HasItems => FilteredItems.Any();
    public bool IsEmpty => !HasItems && !IsLoading;

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            SetProperty(ref _isLoading, value);
            OnPropertyChanged(nameof(CanDeleteOrRename));
            OnPropertyChanged(nameof(CanShare));
            OnPropertyChanged(nameof(CanCreateFolderHere));
            OnPropertyChanged(nameof(CanNavigateUp));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public bool IsShareDialogOpen
    {
        get => _isShareDialogOpen;
        set => SetProperty(ref _isShareDialogOpen, value);
    }

    public string ShareTargetPath
    {
        get => _shareTargetPath;
        set => SetProperty(ref _shareTargetPath, value);
    }

    public UiShareTargetOption? SelectedShareTarget
    {
        get => _selectedShareTarget;
        set => SetProperty(ref _selectedShareTarget, value);
    }

    public UiShareRoleOption? SelectedShareRole
    {
        get => _selectedShareRole;
        set => SetProperty(ref _selectedShareRole, value);
    }

    public string ShareStatusMessage
    {
        get => _shareStatusMessage;
        set
        {
            if (SetProperty(ref _shareStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasShareStatus));
            }
        }
    }

    public bool ShareStatusIsError
    {
        get => _shareStatusIsError;
        set
        {
            if (SetProperty(ref _shareStatusIsError, value))
            {
                OnPropertyChanged(nameof(ShareStatusForeground));
            }
        }
    }

    public bool HasShareStatus => !string.IsNullOrEmpty(_shareStatusMessage);
    public string ShareStatusForeground => _shareStatusIsError ? "#DC2626" : "#059669";
    public bool HasShareGrants => ShareGrants.Count > 0;

    // Notification Properties
    public string NotificationMessage
    {
        get => _notificationMessage;
        set
        {
            SetProperty(ref _notificationMessage, value);
            OnPropertyChanged(nameof(HasNotification));
        }
    }

    public bool NotificationIsError
    {
        get => _notificationIsError;
        set
        {
            if (SetProperty(ref _notificationIsError, value))
            {
                OnPropertyChanged(nameof(NotificationBackground));
                OnPropertyChanged(nameof(NotificationBorderBrush));
                OnPropertyChanged(nameof(NotificationForeground));
                OnPropertyChanged(nameof(NotificationIcon));
            }
        }
    }

    public string NotificationBackground => _notificationIsError ? "#FEF2F2" : "#ECFDF5";
    public string NotificationBorderBrush => _notificationIsError ? "#FECACA" : "#A7F3D0";
    public string NotificationForeground => _notificationIsError ? "#991B1B" : "#065F46";
    public string NotificationIcon => _notificationIsError ? "⚠️" : "ℹ️";

    public bool HasNotification => !string.IsNullOrEmpty(_notificationMessage);

    // Dialog Properties
    public bool IsCreateFolderDialogOpen
    {
        get => _isCreateFolderDialogOpen;
        set => SetProperty(ref _isCreateFolderDialogOpen, value);
    }

    public string NewFolderName
    {
        get => _newFolderName;
        set => SetProperty(ref _newFolderName, value);
    }

    public bool IsRenameDialogOpen
    {
        get => _isRenameDialogOpen;
        set => SetProperty(ref _isRenameDialogOpen, value);
    }

    public string RenameNewName
    {
        get => _renameNewName;
        set => SetProperty(ref _renameNewName, value);
    }

    public bool IsDeleteDialogOpen
    {
        get => _isDeleteDialogOpen;
        set => SetProperty(ref _isDeleteDialogOpen, value);
    }

    public string DeletePromptMessage
    {
        get => _deletePromptMessage;
        set => SetProperty(ref _deletePromptMessage, value);
    }

    public bool IsMoveDialogOpen
    {
        get => _isMoveDialogOpen;
        set => SetProperty(ref _isMoveDialogOpen, value);
    }

    public string MoveTargetPath
    {
        get => _moveTargetPath;
        set => SetProperty(ref _moveTargetPath, value);
    }

    public bool IsPropertiesDialogOpen
    {
        get => _isPropertiesDialogOpen;
        set => SetProperty(ref _isPropertiesDialogOpen, value);
    }

    public bool IsVersionHistoryDialogOpen
    {
        get => _isVersionHistoryDialogOpen;
        set => SetProperty(ref _isVersionHistoryDialogOpen, value);
    }

    public VersionHistoryViewModel? VersionHistoryVm
    {
        get => _versionHistoryVm;
        set => SetProperty(ref _versionHistoryVm, value);
    }

    public bool IsReplicationStatusDialogOpen
    {
        get => _isReplicationStatusDialogOpen;
        set => SetProperty(ref _isReplicationStatusDialogOpen, value);
    }

    public ReplicationStatusViewModel? ReplicationStatusVm
    {
        get => _replicationStatusVm;
        set => SetProperty(ref _replicationStatusVm, value);
    }

    // Commands
    public ICommand RefreshCommand { get; }
    public ICommand NavigateUpCommand { get; }
    public ICommand OpenItemCommand { get; }
    public ICommand SelectTreeNodeCommand { get; }
    public ICommand DismissNotificationCommand { get; }
    public ICommand NavigateBreadcrumbCommand { get; }
    public ICommand TogglePathEditModeCommand { get; }
    public ICommand DownloadItemCommand { get; }

    // Dialog Commands
    public ICommand OpenCreateFolderDialogCommand { get; }
    public ICommand ConfirmCreateFolderCommand { get; }
    public ICommand CancelCreateFolderCommand { get; }

    public ICommand OpenRenameDialogCommand { get; }
    public ICommand ConfirmRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }

    public ICommand OpenDeleteDialogCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }

    public ICommand OpenMoveDialogCommand { get; }
    public ICommand ConfirmMoveCommand { get; }
    public ICommand CancelMoveCommand { get; }

    public ICommand OpenPropertiesDialogCommand { get; }
    public ICommand ClosePropertiesDialogCommand { get; }

    public ICommand OpenVersionHistoryDialogCommand { get; }
    public ICommand CloseVersionHistoryDialogCommand { get; }
    public ICommand OpenReplicationStatusDialogCommand { get; }
    public ICommand CloseReplicationStatusDialogCommand { get; }
    public ICommand OpenShareDialogCommand { get; }
    public ICommand ConfirmShareCommand { get; }
    public ICommand RevokeShareGrantCommand { get; }
    public ICommand CloseShareDialogCommand { get; }

    public Action? WorkspaceMutated { get; set; }

    // Action event for outside listeners (e.g. MainViewModel transfer queue)
    public Action<UiFileItem>? DownloadRequested { get; set; }
    public Action<string, string, long, int>? DownloadVersionRequested { get; set; }
    public Action<string, string, long, int, string?>? DownloadToPathRequested { get; set; }
    public Func<string, Task<string?>>? PickSaveFilePathAsync { get; set; }
    public Func<string, Task<SaveFilePickResult>>? PickSaveFileAsync { get; set; }

    public FileBrowserViewModel(IDfsClient client)
    {
        _client = client;

        // Initialize TreeView Root
        RebuildRootTree("/");

        RebuildBreadcrumbs(CurrentPath);

        RefreshCommand = new RelayCommand(async () =>
        {
            if (IsViewingSharedRoot)
            {
                await LoadSharedRootAsync();
            }
            else
            {
                await LoadDirectoryAsync(CurrentPath);
            }
        });
        NavigateUpCommand = new RelayCommand(async () => await NavigateUpAsync());
        DismissNotificationCommand = new RelayCommand(() => NotificationMessage = "");
        TogglePathEditModeCommand = new RelayCommand(() => IsManualPathMode = !IsManualPathMode);

        NavigateBreadcrumbCommand = new RelayCommand(async param =>
        {
            if (param is UiBreadcrumbItem b)
            {
                if (b.FullPath == "__shared__")
                {
                    await LoadSharedRootAsync();
                }
                else
                {
                    await LoadDirectoryAsync(b.FullPath);
                }
            }
        });

        OpenItemCommand = new RelayCommand(async param =>
        {
            if (param is UiFileItem item)
            {
                if (item.IsFolder)
                {
                    if (_isSharedMode && _activeSharedRootPath is null)
                    {
                        _activeSharedRootPath = item.Path;
                        OnPropertyChanged(nameof(IsViewingSharedRoot));
                        OnPropertyChanged(nameof(CanNavigateUp));
                        OnPropertyChanged(nameof(CanShare));
                        OnPropertyChanged(nameof(CanCreateFolderHere));
                    }
                    await LoadDirectoryAsync(item.Path);
                }
                else
                {
                    await ExecuteDownloadAsync(item);
                }
            }
        });

        DownloadItemCommand = new RelayCommand(async param =>
        {
            var target = param as UiFileItem ?? SelectedItem;
            if (target != null && !target.IsFolder)
            {
                await ExecuteDownloadAsync(target);
            }
        });

        SelectTreeNodeCommand = new RelayCommand(async param =>
        {
            if (param is UiDirectoryNode node)
            {
                await LoadDirectoryAsync(node.FullPath);
            }
        });

        // Dialogs
        OpenCreateFolderDialogCommand = new RelayCommand(() =>
        {
            NewFolderName = "";
            IsCreateFolderDialogOpen = true;
        });
        ConfirmCreateFolderCommand = new RelayCommand(async () => await ExecuteCreateFolderAsync());
        CancelCreateFolderCommand = new RelayCommand(() => IsCreateFolderDialogOpen = false);

        OpenRenameDialogCommand = new RelayCommand(param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem == null) return;
            RenameNewName = SelectedItem.Name;
            IsRenameDialogOpen = true;
        });
        ConfirmRenameCommand = new RelayCommand(async () => await ExecuteRenameAsync());
        CancelRenameCommand = new RelayCommand(() => IsRenameDialogOpen = false);

        OpenDeleteDialogCommand = new RelayCommand(param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem == null) return;
            DeletePromptMessage = $"Bạn có chắc chắn muốn xóa mục '{SelectedItem.Name}' ({(SelectedItem.IsFolder ? "Thư mục" : "Tệp tin")}) vĩnh viễn không?";
            IsDeleteDialogOpen = true;
        });
        ConfirmDeleteCommand = new RelayCommand(async () => await ExecuteDeleteAsync());
        CancelDeleteCommand = new RelayCommand(() => IsDeleteDialogOpen = false);

        OpenMoveDialogCommand = new RelayCommand(param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem == null) return;
            MoveTargetPath = string.IsNullOrWhiteSpace(CurrentPath) ? "/" : CurrentPath;
            IsMoveDialogOpen = true;
        });
        ConfirmMoveCommand = new RelayCommand(async () => await ExecuteMoveAsync());
        CancelMoveCommand = new RelayCommand(() => IsMoveDialogOpen = false);

        OpenPropertiesDialogCommand = new RelayCommand(param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem != null) IsPropertiesDialogOpen = true;
        });
        ClosePropertiesDialogCommand = new RelayCommand(() => IsPropertiesDialogOpen = false);

        OpenVersionHistoryDialogCommand = new RelayCommand(param =>
        {
            var target = param as UiFileItem ?? SelectedItem;
            if (target == null || target.IsFolder) return;

            VersionHistoryVm = new VersionHistoryViewModel(
                _client,
                target.Path,
                target.Name,
                onClose: () => IsVersionHistoryDialogOpen = false,
                onDownloadVersion: (path, localName, size, version) =>
                {
                    _ = ExecuteDownloadVersionAsync(path, localName, size, version);
                });

            IsVersionHistoryDialogOpen = true;
            _ = VersionHistoryVm.LoadVersionsAsync();
        });
        CloseVersionHistoryDialogCommand = new RelayCommand(() => IsVersionHistoryDialogOpen = false);

        OpenReplicationStatusDialogCommand = new RelayCommand(param =>
        {
            var target = param as UiFileItem ?? SelectedItem;
            if (target == null || target.IsFolder) return;

            var previousVm = ReplicationStatusVm;
            ReplicationStatusVm = new ReplicationStatusViewModel(
                _client,
                target.Raw.Id,
                target.Path,
                target.Name,
                onClose: CloseReplicationStatusDialog,
                version: 0);

            previousVm?.Dispose();
            IsReplicationStatusDialogOpen = true;
            _ = ReplicationStatusVm.LoadAsync();
        });
        CloseReplicationStatusDialogCommand = new RelayCommand(CloseReplicationStatusDialog);

        OpenShareDialogCommand = new RelayCommand(async param =>
        {
            var target = param as UiFileItem ?? SelectedItem;
            if (target is null) return;
            SelectedItem = target;
            await OpenShareDialogAsync(target);
        });
        ConfirmShareCommand = new RelayCommand(async () => await ExecuteCreateShareAsync());
        RevokeShareGrantCommand = new RelayCommand(async param =>
        {
            if (param is UiShareGrantItem grantItem)
            {
                await ExecuteRevokeShareGrantAsync(grantItem);
            }
        });
        CloseShareDialogCommand = new RelayCommand(() => IsShareDialogOpen = false);
    }

    public void SetWorkspaceRoot(string workspaceRootPath, bool isAdmin)
    {
        _workspaceRootPath = string.IsNullOrWhiteSpace(workspaceRootPath) ? "/" : workspaceRootPath.TrimEnd('/');
        if (_workspaceRootPath.Length == 0) _workspaceRootPath = "/";
        _isAdminWorkspace = isAdmin;
        OnPropertyChanged(nameof(WorkspaceRootPath));
        OnPropertyChanged(nameof(CanNavigateUp));
        RebuildRootTree(_workspaceRootPath);
        if (!_isSharedMode)
        {
            CurrentPath = _workspaceRootPath;
        }
    }

    public async Task EnterWorkspaceModeAsync()
    {
        _activeSharedRootPath = null;
        IsSharedMode = false;
        RebuildRootTree(_workspaceRootPath);
        await LoadDirectoryAsync(_workspaceRootPath);
    }

    public async Task EnterSharedModeAsync()
    {
        IsSharedMode = true;
        _activeSharedRootPath = null;
        OnPropertyChanged(nameof(IsViewingSharedRoot));
        OnPropertyChanged(nameof(CanNavigateUp));
        OnPropertyChanged(nameof(CanShare));
        OnPropertyChanged(nameof(CanCreateFolderHere));
        await LoadSharedRootAsync();
    }

    public async Task LoadSharedRootAsync()
    {
        var generation = Interlocked.Increment(ref _navigationGeneration);
        IsLoading = true;
        StatusText = "Đang tải danh sách thư mục được chia sẻ...";
        NotificationMessage = "";
        _activeSharedRootPath = null;
        OnPropertyChanged(nameof(IsViewingSharedRoot));
        OnPropertyChanged(nameof(CanNavigateUp));
        OnPropertyChanged(nameof(CanShare));
        OnPropertyChanged(nameof(CanCreateFolderHere));

        try
        {
            var shared = await _client.ListSharedWithMeAsync();
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }

            Items.Clear();
            RootNodes.Clear();
            var sharedRoot = new UiDirectoryNode("Được chia sẻ", "__shared__") { IsExpanded = true };
            foreach (var entry in shared.OrderByDescending(s => s.Item.Kind == ItemKind.Folder).ThenBy(s => s.Item.Name))
            {
                Items.Add(new UiFileItem(entry.Item, $"{entry.OwnerUsername} ({entry.RoleName})"));
                if (entry.Item.Kind == ItemKind.Folder)
                {
                    sharedRoot.Children.Add(new UiDirectoryNode($"{entry.Item.Name} ({entry.RoleName})", entry.Item.Path));
                }
            }
            RootNodes.Add(sharedRoot);
            CurrentPath = "__shared__";
            StatusText = $"{Items.Count} mục được chia sẻ với bạn";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (DfsException ex)
        {
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }
            ShowNotification($"Lỗi tải mục được chia sẻ: {ex.Message} ({ex.Code})", isError: true);
            StatusText = $"Lỗi: {ex.Message}";
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }
            ShowNotification($"Lỗi tải mục được chia sẻ: {ex.Message}", isError: true);
            StatusText = $"Lỗi: {ex.Message}";
        }
        finally
        {
            if (generation == Volatile.Read(ref _navigationGeneration))
            {
                IsLoading = false;
            }
        }
    }

    private void RebuildRootTree(string rootPath)
    {
        RootNodes.Clear();
        var label = rootPath == "/" ? "/" : "My Workspace (" + rootPath + ")";
        var root = new UiDirectoryNode(label, rootPath) { IsExpanded = true };
        if (IsDemoFakeClient(_client) && rootPath == "/projects")
        {
            root.Children.Add(new UiDirectoryNode("dfs", "/projects/dfs"));
        }
        RootNodes.Add(root);
    }

    public async Task LoadDirectoryAsync(string path)
    {
        if (path == "__shared__")
        {
            await LoadSharedRootAsync();
            return;
        }

        if (!_isAdminWorkspace && !_isSharedMode && !IsEqualOrUnder(path, _workspaceRootPath))
        {
            ShowNotification($"Bạn chỉ có thể truy cập bên trong workspace '{_workspaceRootPath}'.", isError: true);
            return;
        }

        var generation = Interlocked.Increment(ref _navigationGeneration);

        IsLoading = true;
        StatusText = "Đang tải danh sách tệp...";
        NotificationMessage = "";

        try
        {
            var results = await _client.ListDirAsync(path);
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }

            Items.Clear();
            foreach (var item in results.OrderByDescending(i => i.Kind == ItemKind.Folder).ThenBy(i => i.Name))
            {
                Items.Add(new UiFileItem(item));
            }

            CurrentPath = path;
            UpdateTreeNodes(path, results);

            var fileCount = Items.Count(i => !i.IsFolder);
            var folderCount = Items.Count(i => i.IsFolder);
            StatusText = $"{Items.Count} mục ({folderCount} thư mục, {fileCount} tệp tin)";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (DfsException ex)
        {
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }
            ShowNotification(ex.Code switch
            {
                ErrorCode.NotFound => $"Không tìm thấy thư mục '{path}'.",
                ErrorCode.Forbidden => $"Bạn không có quyền truy cập vào '{path}'.",
                ErrorCode.Unauthorized => "Phiên làm việc đã hết hạn. Vui lòng đăng nhập lại.",
                ErrorCode.QuotaExceeded => $"Đã vượt giới hạn dung lượng lưu trữ: {ex.Message}",
                _ => $"Lỗi duyệt thư mục: {ex.Message} ({ex.Code})"
            }, isError: true);
            StatusText = $"Lỗi: {ex.Message}";
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }
            ShowNotification($"Lỗi tải thư mục: {ex.Message}", isError: true);
            StatusText = $"Lỗi: {ex.Message}";
        }
        finally
        {
            if (generation == Volatile.Read(ref _navigationGeneration))
            {
                IsLoading = false;
            }
        }
    }

    private void RebuildBreadcrumbs(string path)
    {
        Breadcrumbs.Clear();
        if (_isSharedMode || path == "__shared__")
        {
            Breadcrumbs.Add(new UiBreadcrumbItem("🤝 Được chia sẻ", "__shared__", _activeSharedRootPath is null || path == "__shared__"));
            if (_activeSharedRootPath is null || path == "__shared__") return;

            var rootTrim = _activeSharedRootPath.TrimEnd('/');
            var lastSlash = rootTrim.LastIndexOf('/');
            var rootName = lastSlash >= 0 ? rootTrim[(lastSlash + 1)..] : rootTrim;
            Breadcrumbs.Add(new UiBreadcrumbItem(rootName, rootTrim, string.Equals(path, rootTrim, StringComparison.Ordinal)));

            if (path.Length > rootTrim.Length && path.StartsWith(rootTrim + "/", StringComparison.Ordinal))
            {
                var relParts = path[(rootTrim.Length + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
                var cur = rootTrim;
                for (var i = 0; i < relParts.Length; i++)
                {
                    cur += "/" + relParts[i];
                    Breadcrumbs.Add(new UiBreadcrumbItem(relParts[i], cur, i == relParts.Length - 1));
                }
            }
            return;
        }

        var rootLabel = _workspaceRootPath == "/" ? "🏠 Root" : "🏠 My Workspace";
        Breadcrumbs.Add(new UiBreadcrumbItem(rootLabel, _workspaceRootPath, string.Equals(path, _workspaceRootPath, StringComparison.Ordinal)));

        if (string.IsNullOrEmpty(path) || string.Equals(path, _workspaceRootPath, StringComparison.Ordinal)) return;

        var prefix = _workspaceRootPath == "/" ? "/" : _workspaceRootPath + "/";
        var rel = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path.TrimStart('/');
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var curPath = _workspaceRootPath == "/" ? "" : _workspaceRootPath;
        for (int i = 0; i < parts.Length; i++)
        {
            curPath += "/" + parts[i];
            Breadcrumbs.Add(new UiBreadcrumbItem(parts[i], curPath, i == parts.Length - 1));
        }
    }

    public async Task ExecuteDownloadAsync(UiFileItem item)
    {
        try
        {
            var (proceed, localPath) = await TryResolveSaveFilePathAsync(item.Name);
            if (!proceed)
            {
                return;
            }

            if (DownloadToPathRequested != null)
            {
                var localName = !string.IsNullOrWhiteSpace(localPath) ? Path.GetFileName(localPath) : item.Name;
                DownloadToPathRequested.Invoke(item.Path, localName, item.Raw.Size, 0, localPath);
            }
            else
            {
                DownloadRequested?.Invoke(item);
            }

            ShowNotification($"Đã xếp tệp '{item.Name}' vào Hàng đợi truyền tải (Download).", isError: false);
        }
        catch (Exception ex)
        {
            ShowNotification($"Không thể bắt đầu tải xuống '{item.Name}': {ex.Message}", isError: true);
        }
    }

    public async Task ExecuteDownloadVersionAsync(string path, string localName, long size, int version)
    {
        try
        {
            var (proceed, localPath) = await TryResolveSaveFilePathAsync(localName);
            if (!proceed)
            {
                return;
            }

            if (DownloadToPathRequested != null)
            {
                var resolvedName = !string.IsNullOrWhiteSpace(localPath) ? Path.GetFileName(localPath) : localName;
                DownloadToPathRequested.Invoke(path, resolvedName, size, version, localPath);
            }
            else
            {
                DownloadVersionRequested?.Invoke(path, localName, size, version);
            }

            ShowNotification($"Đã xếp phiên bản '{localName}' vào Hàng đợi truyền tải.", isError: false);
        }
        catch (Exception ex)
        {
            ShowNotification($"Không thể tải phiên bản '{localName}': {ex.Message}", isError: true);
        }
    }

    private async Task<(bool Proceed, string? LocalPath)> TryResolveSaveFilePathAsync(string suggestedFileName)
    {
        if (PickSaveFileAsync != null)
        {
            var pick = await PickSaveFileAsync(suggestedFileName);
            if (pick.Cancelled)
            {
                return (false, null);
            }

            if (!string.IsNullOrWhiteSpace(pick.ErrorMessage))
            {
                ShowNotification(pick.ErrorMessage, isError: true);
                return (false, null);
            }

            return (true, pick.LocalPath);
        }

        if (PickSaveFilePathAsync != null)
        {
            var localPath = await PickSaveFilePathAsync(suggestedFileName);
            if (string.IsNullOrWhiteSpace(localPath))
            {
                return (false, null);
            }

            return (true, localPath);
        }

        return (true, null);
    }

    private async Task NavigateUpAsync()
    {
        if (_isSharedMode)
        {
            if (_activeSharedRootPath is null || string.Equals(CurrentPath, _activeSharedRootPath, StringComparison.Ordinal))
            {
                await LoadSharedRootAsync();
                return;
            }

            var trimmedShared = CurrentPath.TrimEnd('/');
            var slashShared = trimmedShared.LastIndexOf('/');
            var parentShared = slashShared <= 0 ? _activeSharedRootPath : trimmedShared[..slashShared];
            if (!IsEqualOrUnder(parentShared, _activeSharedRootPath))
            {
                await LoadSharedRootAsync();
                return;
            }

            await LoadDirectoryAsync(parentShared);
            return;
        }

        if (string.IsNullOrEmpty(CurrentPath) || string.Equals(CurrentPath, _workspaceRootPath, StringComparison.Ordinal))
        {
            await LoadDirectoryAsync(_workspaceRootPath);
            return;
        }

        var trimmed = CurrentPath.TrimEnd('/');
        var lastSlash = trimmed.LastIndexOf('/');
        var parent = lastSlash <= 0 ? "/" : trimmed[..lastSlash];
        if (!_isAdminWorkspace && !IsEqualOrUnder(parent, _workspaceRootPath))
        {
            parent = _workspaceRootPath;
        }

        await LoadDirectoryAsync(parent);
    }

    private async Task ExecuteCreateFolderAsync()
    {
        var folderName = NewFolderName?.Trim();
        if (string.IsNullOrWhiteSpace(folderName))
        {
            ShowNotification("Tên thư mục không được để trống.", isError: true);
            return;
        }

        if (Items.Any(i => i.Name.Equals(folderName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowNotification($"Thư mục '{folderName}' đã tồn tại trong thư mục hiện tại.", isError: true);
            return;
        }

        IsCreateFolderDialogOpen = false;
        var folderPath = CurrentPath == "/" ? $"/{folderName}" : $"{CurrentPath}/{folderName}";

        try
        {
            ItemInfo created;
            try
            {
                created = await _client.CreateFolderAsync(folderPath);
            }
            catch (NotSupportedException)
            {
                created = new ItemInfo(
                    Id: $"i-{Guid.NewGuid():N}"[..8],
                    Path: folderPath,
                    Name: folderName,
                    Kind: ItemKind.Folder,
                    Size: 0,
                    OwnerId: "demo",
                    CurrentVersion: 0,
                    ModifiedAt: DateTime.UtcNow);
            }

            Items.Insert(0, new UiFileItem(created));
            AddFolderToTree(folderPath, folderName);
            ShowNotification($"Đã tạo thư mục '{folderName}' thành công.", isError: false);
            StatusText = $"Đã tạo thư mục: {folderPath}";
            OnPropertyChanged(nameof(FilteredItems));
        }
        catch (DfsException ex)
        {
            ShowNotification(ex.Code switch
            {
                ErrorCode.AlreadyExists => $"Thư mục '{folderName}' đã tồn tại.",
                ErrorCode.Forbidden => "Bạn không có quyền tạo thư mục tại đây.",
                _ => $"Lỗi tạo thư mục: {ex.Message} ({ex.Code})"
            }, isError: true);
        }
        catch (Exception ex)
        {
            ShowNotification($"Lỗi tạo thư mục: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteRenameAsync()
    {
        if (SelectedItem == null) return;

        var targetItem = SelectedItem;
        var newName = RenameNewName?.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            ShowNotification("Tên mới không được để trống.", isError: true);
            return;
        }

        if (newName == targetItem.Name)
        {
            IsRenameDialogOpen = false;
            return;
        }

        if (Items.Any(i => i != targetItem && i.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowNotification($"Mục '{newName}' đã tồn tại trong thư mục hiện tại.", isError: true);
            return;
        }

        IsRenameDialogOpen = false;
        var oldPath = targetItem.Path;
        var parentDir = Path.GetDirectoryName(oldPath)?.Replace('\\', '/') ?? "/";
        var newPath = parentDir == "/" ? $"/{newName}" : $"{parentDir}/{newName}";

        try
        {
            ItemInfo renamed;
            try
            {
                renamed = await _client.RenameAsync(oldPath, newName);
            }
            catch (NotSupportedException)
            {
                renamed = new ItemInfo(
                    Id: targetItem.Raw.Id,
                    Path: newPath,
                    Name: newName,
                    Kind: targetItem.Raw.Kind,
                    Size: targetItem.Raw.Size,
                    OwnerId: targetItem.Raw.OwnerId,
                    CurrentVersion: targetItem.Raw.CurrentVersion,
                    ModifiedAt: DateTime.UtcNow);
            }

            var index = Items.IndexOf(targetItem);
            if (index >= 0)
            {
                Items[index] = new UiFileItem(renamed);
                SelectedItem = Items[index];
            }

            ShowNotification($"Đã đổi tên '{targetItem.Name}' thành '{newName}'.", isError: false);
            StatusText = $"Đã đổi tên: {newPath}";
            OnPropertyChanged(nameof(FilteredItems));
        }
        catch (DfsException ex)
        {
            ShowNotification(ex.Code switch
            {
                ErrorCode.NotFound => "Không tìm thấy mục cần đổi tên.",
                ErrorCode.AlreadyExists => $"Tên '{newName}' đã tồn tại trong thư mục.",
                ErrorCode.Forbidden => "Bạn không có quyền đổi tên mục này.",
                _ => $"Lỗi đổi tên: {ex.Message} ({ex.Code})"
            }, isError: true);
        }
        catch (Exception ex)
        {
            ShowNotification($"Lỗi đổi tên: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteDeleteAsync()
    {
        if (SelectedItem == null) return;

        var targetItem = SelectedItem;
        IsDeleteDialogOpen = false;

        try
        {
            try
            {
                await _client.DeleteItemAsync(targetItem.Path);
            }
            catch (NotSupportedException) { }

            Items.Remove(targetItem);
            SelectedItem = null;
            ShowNotification($"Đã xóa '{targetItem.Name}' thành công.", isError: false);
            StatusText = $"Đã xóa mục: {targetItem.Path}";
            OnPropertyChanged(nameof(FilteredItems));
            WorkspaceMutated?.Invoke();
        }
        catch (DfsException ex)
        {
            ShowNotification(ex.Code switch
            {
                ErrorCode.NotFound => "Mục đã bị xóa hoặc không tìm thấy.",
                ErrorCode.Forbidden => "Bạn không có quyền xóa mục này.",
                _ => $"Lỗi xóa mục: {ex.Message} ({ex.Code})"
            }, isError: true);
        }
        catch (Exception ex)
        {
            ShowNotification($"Lỗi xóa: {ex.Message}", isError: true);
        }
    }

    private async Task ExecuteMoveAsync()
    {
        if (SelectedItem == null) return;

        var targetItem = SelectedItem;
        var destinationFolder = MoveTargetPath?.Trim();
        if (string.IsNullOrWhiteSpace(destinationFolder))
        {
            ShowNotification("Đường dẫn đích không được để trống.", isError: true);
            return;
        }

        IsMoveDialogOpen = false;

        try
        {
            try
            {
                await _client.MoveAsync(targetItem.Path, destinationFolder);
            }
            catch (NotSupportedException) { }

            if (destinationFolder != CurrentPath)
            {
                Items.Remove(targetItem);
                SelectedItem = null;
            }

            ShowNotification($"Đã di chuyển '{targetItem.Name}' sang '{destinationFolder}'.", isError: false);
            StatusText = $"Đã di chuyển tới: {destinationFolder}";
            OnPropertyChanged(nameof(FilteredItems));
        }
        catch (DfsException ex)
        {
            ShowNotification(ex.Code switch
            {
                ErrorCode.NotFound => "Đường dẫn nguồn hoặc đích không tồn tại.",
                ErrorCode.AlreadyExists => "Tệp hoặc thư mục trùng tên đã tồn tại ở đích đến.",
                ErrorCode.Forbidden => "Bạn không có quyền di chuyển mục này.",
                ErrorCode.QuotaExceeded => $"Thư mục đích vượt quá giới hạn dung lượng: {ex.Message}",
                _ => $"Lỗi di chuyển: {ex.Message} ({ex.Code})"
            }, isError: true);
        }
        catch (Exception ex)
        {
            ShowNotification($"Lỗi di chuyển: {ex.Message}", isError: true);
        }
    }

    private async Task OpenShareDialogAsync(UiFileItem target)
    {
        ShareTargetPath = target.Path;
        ShareStatusMessage = "";
        ShareStatusIsError = false;
        SelectedShareRole = ShareRoleOptions.FirstOrDefault(r => r.RoleId == BuiltInRoles.EditorId) ?? ShareRoleOptions.FirstOrDefault();
        IsShareDialogOpen = true;
        await LoadShareDialogDataAsync(target.Path);
    }

    private async Task LoadShareDialogDataAsync(string path)
    {
        try
        {
            var targets = await _client.ListShareTargetsAsync();
            ShareTargetOptions.Clear();
            foreach (var u in targets.Users)
            {
                ShareTargetOptions.Add(new UiShareTargetOption(SubjectType.User, u.Id, $"👤 {u.Username}"));
            }
            foreach (var g in targets.Groups)
            {
                ShareTargetOptions.Add(new UiShareTargetOption(SubjectType.Group, g.Id, $"👥 Nhóm: {g.Name}"));
            }
            SelectedShareTarget = ShareTargetOptions.FirstOrDefault();

            var grants = await _client.ListGrantsAsync(path: path);
            ShareGrants.Clear();
            var userNames = targets.Users.ToDictionary(u => u.Id, u => u.Username, StringComparer.Ordinal);
            var groupNames = targets.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
            foreach (var g in grants)
            {
                var subjectLabel = g.SubjectType == SubjectType.Group
                    ? $"👥 {groupNames.GetValueOrDefault(g.SubjectId, g.SubjectId)}"
                    : $"👤 {userNames.GetValueOrDefault(g.SubjectId, g.SubjectId)}";
                var roleLabel = ShareRoleOptions.FirstOrDefault(r => r.RoleId == g.RoleId)?.DisplayName ?? g.RoleId;
                var canRevoke = !g.Id.StartsWith("g-owner-", StringComparison.Ordinal);
                ShareGrants.Add(new UiShareGrantItem(g.Id, subjectLabel, roleLabel, canRevoke));
            }
            OnPropertyChanged(nameof(HasShareGrants));
        }
        catch (DfsException ex)
        {
            ShareStatusIsError = true;
            ShareStatusMessage = ex.Code == ErrorCode.Forbidden
                ? "Bạn không có quyền chia sẻ (cần quyền Owner / item.share)."
                : $"Không thể tải thông tin chia sẻ: {ex.Message}";
        }
        catch (Exception ex)
        {
            ShareStatusIsError = true;
            ShareStatusMessage = $"Lỗi tải thông tin chia sẻ: {ex.Message}";
        }
    }

    private async Task ExecuteCreateShareAsync()
    {
        if (SelectedShareTarget is null || SelectedShareRole is null || string.IsNullOrWhiteSpace(ShareTargetPath))
        {
            ShareStatusIsError = true;
            ShareStatusMessage = "Vui lòng chọn người/nhóm nhận và vai trò.";
            return;
        }

        try
        {
            await _client.CreateGrantAsync(
                SelectedShareRole.RoleId,
                SelectedShareTarget.SubjectType,
                SelectedShareTarget.Id,
                ShareTargetPath);
            ShareStatusIsError = false;
            ShareStatusMessage = $"Đã chia sẻ '{ShareTargetPath}' cho {SelectedShareTarget.DisplayName}.";
            await LoadShareDialogDataAsync(ShareTargetPath);
        }
        catch (DfsException ex)
        {
            ShareStatusIsError = true;
            ShareStatusMessage = ex.Code == ErrorCode.Forbidden
                ? "Bạn không có quyền cấp quyền chia sẻ tại đây."
                : $"Không thể chia sẻ: {ex.Message}";
        }
        catch (Exception ex)
        {
            ShareStatusIsError = true;
            ShareStatusMessage = $"Lỗi chia sẻ: {ex.Message}";
        }
    }

    private async Task ExecuteRevokeShareGrantAsync(UiShareGrantItem grantItem)
    {
        try
        {
            await _client.RevokeGrantAsync(grantItem.GrantId);
            ShareStatusIsError = false;
            ShareStatusMessage = "Đã thu hồi quyền chia sẻ.";
            await LoadShareDialogDataAsync(ShareTargetPath);
        }
        catch (DfsException ex)
        {
            ShareStatusIsError = true;
            ShareStatusMessage = $"Không thể thu hồi quyền: {ex.Message}";
        }
        catch (Exception ex)
        {
            ShareStatusIsError = true;
            ShareStatusMessage = $"Lỗi thu hồi quyền: {ex.Message}";
        }
    }

    private static bool IsEqualOrUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(root) || root == "/") return path.StartsWith('/');
        return string.Equals(path, root, StringComparison.Ordinal) ||
               path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    private void ShowNotification(string message, bool isError)
    {
        NotificationMessage = message;
        NotificationIsError = isError;
    }

    private void UpdateTreeNodes(string path, IReadOnlyList<ItemInfo> children)
    {
        var folderChildren = children.Where(c => c.Kind == ItemKind.Folder).ToList();
        if (folderChildren.Count == 0) return;

        var targetNode = FindNode(RootNodes, path);
        if (targetNode == null) return;

        foreach (var folder in folderChildren)
        {
            if (!targetNode.Children.Any(c => c.FullPath == folder.Path))
            {
                targetNode.Children.Add(new UiDirectoryNode(folder.Name, folder.Path));
            }
        }
    }

    private void AddFolderToTree(string fullPath, string name)
    {
        var parentPath = Path.GetDirectoryName(fullPath)?.Replace('\\', '/') ?? "/";
        var parentNode = FindNode(RootNodes, parentPath);
        if (parentNode != null && !parentNode.Children.Any(c => c.FullPath == fullPath))
        {
            parentNode.Children.Add(new UiDirectoryNode(name, fullPath));
            parentNode.IsExpanded = true;
        }
    }

    private static UiDirectoryNode? FindNode(IEnumerable<UiDirectoryNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (node.FullPath == path) return node;
            var found = FindNode(node.Children, path);
            if (found != null) return found;
        }
        return null;
    }

    private void CloseReplicationStatusDialog()
    {
        var vm = ReplicationStatusVm;
        if (vm is null && !IsReplicationStatusDialogOpen)
        {
            return;
        }

        ReplicationStatusVm = null;
        IsReplicationStatusDialogOpen = false;
        vm?.Dispose();
    }

    private static bool IsDemoFakeClient(IDfsClient client) =>
        client.GetType().FullName?.StartsWith("Dfs.Fakes.", StringComparison.Ordinal) == true;
}
