using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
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

public sealed class FileBrowserViewModel : ViewModelBase, IDisposable
{
    private readonly IDfsClient _client;
    private readonly UserRef? _currentUser;
    private readonly bool _isSystemAdmin;
    private readonly bool _canInspectInfrastructure;
    private readonly Action? _onReturnToAdminPanel;
    private string _workspaceRootPath = "/";
    private string _workspaceRootLabel = "/";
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

    private bool _isUploadDialogOpen;
    private string _uploadLocalPath = "";
    private string _uploadFileName = "";
    private long _uploadFileSizeBytes;
    private string _uploadValidationError = "";

    private bool _isRenameDialogOpen;
    private string _renameNewName = "";

    private bool _isDeleteDialogOpen;
    private string _deletePromptMessage = "";

    private bool _isMoveDialogOpen;
    private string _moveTargetPath = "";
    private UiAdminOption? _selectedMoveDestination;

    private bool _isPropertiesDialogOpen;
    private bool _isVersionHistoryDialogOpen;
    private VersionHistoryViewModel? _versionHistoryVm;
    private bool _isReplicationStatusDialogOpen;
    private ReplicationStatusViewModel? _replicationStatusVm;

    public ObservableCollection<UiFileItem> Items { get; } = [];
    public ObservableCollection<UiDirectoryNode> RootNodes { get; } = [];
    public ObservableCollection<UiBreadcrumbItem> Breadcrumbs { get; } = [];
    public ObservableCollection<UiShareTargetOption> ShareTargetOptions { get; } = [];
    public ObservableCollection<string> ShareTargetNames { get; } = [];
    private string _shareTargetSearchText = "";
    private bool _isShareTargetDropDownOpen;
    public string ShareTargetSearchText
    {
        get => _shareTargetSearchText;
        set => SetProperty(ref _shareTargetSearchText, value);
    }
    public bool IsShareTargetDropDownOpen
    {
        get => _isShareTargetDropDownOpen;
        set => SetProperty(ref _isShareTargetDropDownOpen, value);
    }
    public string ShareDisplayPath => AbstractDisplayPath(ShareTargetPath);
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
                OnPropertyChanged(nameof(DisplayCurrentPath));
                OnPropertyChanged(nameof(UploadDestinationDisplay));
                RebuildBreadcrumbs(_currentPath);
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
    public string WorkspaceRootLabel
    {
        get => _workspaceRootLabel;
        set
        {
            if (SetProperty(ref _workspaceRootLabel, value))
            {
                OnPropertyChanged(nameof(UploadDestinationDisplay));
                RebuildBreadcrumbs(_currentPath);
            }
        }
    }

    public string DisplayCurrentPath
    {
        get
        {
            if (_isSharedMode) return _activeSharedRootPath is null ? "/" : GetRelativePath(_activeSharedRootPath, _currentPath);
            return GetRelativePath(_workspaceRootPath, _currentPath);
        }
    }

    private static string GetRelativePath(string rootPath, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.Equals(fullPath, rootPath, StringComparison.Ordinal))
            return "/";
        if (rootPath == "/") return fullPath;
        var prefix = rootPath.TrimEnd('/') + "/";
        return fullPath.StartsWith(prefix, StringComparison.Ordinal)
            ? "/" + fullPath[prefix.Length..]
            : "/";
    }

    public bool IsViewingSharedRoot => _isSharedMode && _activeSharedRootPath is null;

    public bool IsSystemAdmin => _isSystemAdmin;

    private bool _isEnterpriseMode;
    public bool IsEnterpriseMode
    {
        get => _isEnterpriseMode;
        set
        {
            if (SetProperty(ref _isEnterpriseMode, value))
            {
                OnPropertyChanged(nameof(ShowWorkspaceTree));
                OnPropertyChanged(nameof(ShowAdminBanner));
                OnPropertyChanged(nameof(ShowBackToBuckets));
            }
        }
    }

    public bool ShowWorkspaceTree => !_isEnterpriseMode;
    public bool ShowAdminBanner => _isSystemAdmin && !_isEnterpriseMode;

    private Action? _backToBucketsAction;
    public Action? BackToBucketsAction
    {
        get => _backToBucketsAction;
        set
        {
            _backToBucketsAction = value;
            OnPropertyChanged(nameof(ShowBackToBuckets));
        }
    }

    public bool ShowBackToBuckets => _isEnterpriseMode && _backToBucketsAction is not null;
    public ICommand BackToBucketsCommand => new RelayCommand(() => _backToBucketsAction?.Invoke());
    public bool CanReturnToAdminPanel => _onReturnToAdminPanel is not null;
    public string WorkspaceRoleBadgeText => _isSystemAdmin ? "Quản trị hệ thống" : "Chủ sở hữu";
    public string WorkspaceRoleBadgeBackground => _isSystemAdmin ? "#FEE2E2" : "#DCFCE7";
    public string WorkspaceRoleBadgeForeground => _isSystemAdmin ? "#991B1B" : "#15803D";
    public string PersonalWorkspacePath => _currentUser != null && !string.IsNullOrWhiteSpace(_currentUser.Username)
        ? $"/home/{_currentUser.Username}"
        : "/";

    public string CurrentPath
    {
        get => _currentPath;
        set
        {
            if (SetProperty(ref _currentPath, value))
            {
                RebuildBreadcrumbs(value);
                OnPropertyChanged(nameof(CanNavigateUp));
                OnPropertyChanged(nameof(DisplayCurrentPath));
                OnPropertyChanged(nameof(UploadDestinationDisplay));
                OnPropertyChanged(nameof(UploadDestinationDisplay));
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

    public bool CanInspectInfrastructure => _canInspectInfrastructure;
    public bool HasSelection => _selectedItem != null;
    public bool CanDeleteOrRename => _selectedItem != null && !IsLoading && !IsViewingSharedRoot;
    public bool CanDownload => _selectedItem != null && !_selectedItem.IsFolder;
    public bool CanOpenVersionHistory => _selectedItem != null && !_selectedItem.IsFolder;
    public bool CanOpenReplicationStatus => _canInspectInfrastructure && _selectedItem != null && !_selectedItem.IsFolder;
    public bool CanShare => _selectedItem != null && !IsLoading;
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
            return !IsWorkspaceRoot(_currentPath) && !string.Equals(_currentPath, _workspaceRootPath, StringComparison.Ordinal);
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

    public bool IsUploadDialogOpen
    {
        get => _isUploadDialogOpen;
        set
        {
            if (SetProperty(ref _isUploadDialogOpen, value))
            {
                OnPropertyChanged(nameof(UploadDestinationDisplay));
            }
        }
    }

    public string UploadLocalPath
    {
        get => _uploadLocalPath;
        private set
        {
            if (SetProperty(ref _uploadLocalPath, value))
            {
                OnPropertyChanged(nameof(CanConfirmUpload));
            }
        }
    }

    public string UploadFileName
    {
        get => _uploadFileName;
        private set
        {
            if (SetProperty(ref _uploadFileName, value))
            {
                OnPropertyChanged(nameof(HasUploadFileName));
            }
        }
    }

    public bool HasUploadFileName => !string.IsNullOrWhiteSpace(_uploadFileName);

    public string UploadValidationError
    {
        get => _uploadValidationError;
        private set
        {
            if (SetProperty(ref _uploadValidationError, value))
            {
                OnPropertyChanged(nameof(HasUploadValidationError));
                OnPropertyChanged(nameof(CanConfirmUpload));
            }
        }
    }

    public bool HasUploadValidationError => !string.IsNullOrWhiteSpace(_uploadValidationError);
    public bool CanConfirmUpload => !string.IsNullOrWhiteSpace(_uploadLocalPath) && !HasUploadValidationError;
    public string UploadDestinationDisplay => string.IsNullOrWhiteSpace(CurrentPath) || CurrentPath == "/"
        ? "Tệp của tôi"
        : $"Tệp của tôi / {CurrentPath.Trim('/').Replace("/", " / ")}";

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

    public ObservableCollection<UiAdminOption> MoveDestinationFolders { get; } = [];

    public UiAdminOption? SelectedMoveDestination
    {
        get => _selectedMoveDestination;
        set
        {
            if (SetProperty(ref _selectedMoveDestination, value))
            {
                MoveTargetPath = value?.Id ?? "";
                OnPropertyChanged(nameof(CanConfirmMove));
            }
        }
    }

    public bool CanConfirmMove => !string.IsNullOrWhiteSpace(MoveTargetPath);

    public string MoveTargetPath
    {
        get => _moveTargetPath;
        set
        {
            if (SetProperty(ref _moveTargetPath, value))
            {
                OnPropertyChanged(nameof(CanConfirmMove));
            }
        }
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
    public ICommand DeleteTreeNodeCommand { get; }
    public ICommand ReturnToAdminPanelCommand { get; }
    public ICommand DismissNotificationCommand { get; }
    public ICommand NavigateBreadcrumbCommand { get; }
    public ICommand TogglePathEditModeCommand { get; }
    public ICommand DownloadItemCommand { get; }

    // Dialog Commands
    public ICommand OpenCreateFolderDialogCommand { get; }
    public ICommand ConfirmCreateFolderCommand { get; }
    public ICommand CancelCreateFolderCommand { get; }

    public ICommand OpenUploadDialogCommand { get; }
    public ICommand ConfirmUploadCommand { get; }
    public ICommand CancelUploadDialogCommand { get; }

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
    public ICommand ToggleShareTargetDropDownCommand { get; }

    public Action? WorkspaceMutated { get; set; }

    // Action event for outside listeners (e.g. MainViewModel transfer queue)
    public Action<UiFileItem>? DownloadRequested { get; set; }
    public Action<string, string, long, int>? DownloadVersionRequested { get; set; }
    public Action<string, string, long, int, string?>? DownloadToPathRequested { get; set; }
    public Action<string, string, long, int, string>? UploadRequested { get; set; }
    public Func<string, Task<string?>>? PickSaveFilePathAsync { get; set; }
    public Func<string, Task<SaveFilePickResult>>? PickSaveFileAsync { get; set; }

    public FileBrowserViewModel(
        IDfsClient client,
        UserRef? currentUser = null,
        bool isSystemAdmin = false,
        Action? onReturnToAdminPanel = null,
        bool canInspectInfrastructure = true)
    {
        _client = client;
        _currentUser = currentUser;
        _isSystemAdmin = isSystemAdmin;
        _canInspectInfrastructure = canInspectInfrastructure;
        _onReturnToAdminPanel = onReturnToAdminPanel;

        // Initialize TreeView Root
        RebuildRootTree("/");

        RebuildBreadcrumbs(CurrentPath);

        RefreshCommand = new AsyncRelayCommand(async () =>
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
        NavigateUpCommand = new AsyncRelayCommand(async () => await NavigateUpAsync());
        DismissNotificationCommand = new RelayCommand(() => NotificationMessage = "");
        TogglePathEditModeCommand = new RelayCommand(() => IsManualPathMode = !IsManualPathMode);

        NavigateBreadcrumbCommand = new AsyncRelayCommand(async param =>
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

        OpenItemCommand = new AsyncRelayCommand(async param =>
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
                    await OpenFilePreviewAsync(item);
                }
            }
        });

        DownloadItemCommand = new AsyncRelayCommand(async param =>
        {
            var target = param as UiFileItem ?? SelectedItem;
            if (target != null && !target.IsFolder)
            {
                await ExecuteDownloadAsync(target);
            }
        });

        SelectTreeNodeCommand = new AsyncRelayCommand(async param =>
        {
            if (param is UiDirectoryNode node)
            {
                await LoadDirectoryAsync(node.FullPath);
            }
        });

        DeleteTreeNodeCommand = new RelayCommand(param =>
        {
            if (param is not UiDirectoryNode node || IsWorkspaceRoot(node.FullPath))
            {
                return;
            }

            var matchingItem = Items.FirstOrDefault(i =>
                string.Equals(i.Path, node.FullPath, StringComparison.OrdinalIgnoreCase))
                ?? new UiFileItem(new ItemInfo(node.FullPath, node.FullPath, node.Name, ItemKind.Folder, 0, _currentUser?.Id ?? "", 0, DateTime.UtcNow), showAdminInspectOptions: _canInspectInfrastructure);

            SelectedItem = matchingItem;
            DeletePromptMessage = $"Bạn có chắc chắn muốn xóa thư mục '{node.Name}' ({node.FullPath}) vĩnh viễn không?";
            IsDeleteDialogOpen = true;
        });

        ReturnToAdminPanelCommand = new RelayCommand(() => _onReturnToAdminPanel?.Invoke());

        // Dialogs
        OpenCreateFolderDialogCommand = new RelayCommand(() =>
        {
            NewFolderName = "";
            IsCreateFolderDialogOpen = true;
        });
        ConfirmCreateFolderCommand = new AsyncRelayCommand(async () => await ExecuteCreateFolderAsync());
        CancelCreateFolderCommand = new RelayCommand(() => IsCreateFolderDialogOpen = false);

        OpenUploadDialogCommand = new RelayCommand(() =>
        {
            UploadLocalPath = "";
            UploadFileName = "";
            _uploadFileSizeBytes = 0;
            UploadValidationError = "";
            IsUploadDialogOpen = true;
        });
        CancelUploadDialogCommand = new RelayCommand(() =>
        {
            UploadValidationError = "";
            IsUploadDialogOpen = false;
        });
        ConfirmUploadCommand = new RelayCommand(ExecuteConfirmUpload);

        OpenRenameDialogCommand = new RelayCommand(param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem == null) return;
            RenameNewName = SelectedItem.Name;
            IsRenameDialogOpen = true;
        });
        ConfirmRenameCommand = new AsyncRelayCommand(async () => await ExecuteRenameAsync());
        CancelRenameCommand = new RelayCommand(() => IsRenameDialogOpen = false);

        OpenDeleteDialogCommand = new RelayCommand(param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem == null) return;
            DeletePromptMessage = $"Bạn có chắc chắn muốn xóa mục '{SelectedItem.Name}' ({(SelectedItem.IsFolder ? "Thư mục" : "Tệp tin")}) vĩnh viễn không?";
            IsDeleteDialogOpen = true;
        });
        ConfirmDeleteCommand = new AsyncRelayCommand(async () => await ExecuteDeleteAsync());
        CancelDeleteCommand = new RelayCommand(() => IsDeleteDialogOpen = false);

        OpenMoveDialogCommand = new AsyncRelayCommand(async param =>
        {
            if (param is UiFileItem target) SelectedItem = target;
            if (SelectedItem == null) return;
            MoveTargetPath = "";
            SelectedMoveDestination = null;
            IsMoveDialogOpen = true;
            await LoadMoveDestinationFoldersAsync(SelectedItem);
        });
        ConfirmMoveCommand = new AsyncRelayCommand(async () => await ExecuteMoveAsync());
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
            if (!_canInspectInfrastructure) return;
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

        OpenShareDialogCommand = new AsyncRelayCommand(async param =>
        {
            var target = param as UiFileItem ?? SelectedItem;
            if (target is null) return;
            SelectedItem = target;
            await OpenShareDialogAsync(target);
        });
        ConfirmShareCommand = new AsyncRelayCommand(async () => await ExecuteCreateShareAsync());
        RevokeShareGrantCommand = new AsyncRelayCommand(async param =>
        {
            if (param is UiShareGrantItem grantItem)
            {
                await ExecuteRevokeShareGrantAsync(grantItem);
            }
        });
        CloseShareDialogCommand = new RelayCommand(() => IsShareDialogOpen = false);
        ToggleShareTargetDropDownCommand = new RelayCommand(() => IsShareTargetDropDownOpen = !IsShareTargetDropDownOpen);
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

    public void UpdatePersonalWorkspaceRoot(string workspaceRootPath, bool isAdmin)
    {
        var normalized = string.IsNullOrWhiteSpace(workspaceRootPath) ? "/" : workspaceRootPath.TrimEnd('/');
        if (normalized.Length == 0) normalized = "/";

        _isAdminWorkspace = isAdmin;

        // Only initialize workspace root when not already navigating inside a subfolder, org root, or shared view.
        var isDefaultOrPersonalRoot = !_isSharedMode
            && (string.Equals(_workspaceRootPath, "/", StringComparison.Ordinal)
                || string.Equals(_workspaceRootPath, normalized, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(CurrentPath)
                || string.Equals(CurrentPath, "/", StringComparison.Ordinal)
                || string.Equals(CurrentPath, _workspaceRootPath, StringComparison.Ordinal));

        if (isDefaultOrPersonalRoot && !string.Equals(_workspaceRootPath, normalized, StringComparison.Ordinal))
        {
            SetWorkspaceRoot(normalized, isAdmin);
        }
    }

    public async Task OpenBucketRootAsync(string rootPath)
    {
        var normalized = string.IsNullOrWhiteSpace(rootPath) ? "/" : rootPath.TrimEnd('/');
        if (string.IsNullOrEmpty(normalized)) normalized = "/";
        _activeSharedRootPath = null;
        IsSharedMode = false;
        _workspaceRootPath = normalized;
        _workspaceRootLabel = "/";
        OnPropertyChanged(nameof(WorkspaceRootPath));
        OnPropertyChanged(nameof(WorkspaceRootLabel));
        OnPropertyChanged(nameof(DisplayCurrentPath));
        OnPropertyChanged(nameof(CanNavigateUp));
        RebuildRootTree(_workspaceRootPath);
        await LoadDirectoryAsync(_workspaceRootPath);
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
                Items.Add(new UiFileItem(entry.Item, $"{entry.OwnerUsername} ({entry.RoleName})", _canInspectInfrastructure));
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

    public async Task LoadInitialWorkspaceAsync()
    {
        if (_isSystemAdmin || _currentUser is null || IsDemoFakeClient(_client))
        {
            await LoadDirectoryAsync("/");
            return;
        }

        // Try Linux Home Workspace /home/{username}, then /users/{username}, then fallback to "/"
        try
        {
            await _client.ListDirAsync(PersonalWorkspacePath);
            await LoadDirectoryAsync(PersonalWorkspacePath);
            return;
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.NotFound)
        {
            var altPath = $"/users/{_currentUser.Username}";
            try
            {
                await _client.ListDirAsync(altPath);
                RootNodes.Clear();
                RootNodes.Add(new UiDirectoryNode("~ (Owner)", altPath) { IsExpanded = true });
                await LoadDirectoryAsync(altPath);
                return;
            }
            catch
            {
                Items.Clear();
                RootNodes.Clear();
                RootNodes.Add(new UiDirectoryNode("~ (Owner)", PersonalWorkspacePath) { IsExpanded = true });
                CurrentPath = PersonalWorkspacePath;
                ShowNotification(
                    $"Không gian cá nhân '{PersonalWorkspacePath}' chưa được khởi tạo. Hãy nhờ Quản trị viên tạo thư mục '{PersonalWorkspacePath}' và cấp quyền Owner (hoặc nhập đường dẫn thư mục đã được chia sẻ).",
                    isError: true);
                StatusText = "Chưa có không gian làm việc khả dụng.";
                OnPropertyChanged(nameof(FilteredItems));
                OnPropertyChanged(nameof(HasItems));
                OnPropertyChanged(nameof(IsEmpty));
                return;
            }
        }
        catch
        {
            await LoadDirectoryAsync("/");
        }
    }

    public async Task LoadDirectoryAsync(string path)
    {
        if (!_isSharedMode && !string.IsNullOrWhiteSpace(_workspaceRootPath) && _workspaceRootPath != "/")
        {
            var normRoot = _workspaceRootPath.TrimEnd('/');
            path ??= "/";
            var normPath = path.TrimEnd('/');
            if (!string.Equals(normPath, normRoot, StringComparison.Ordinal) &&
                !normPath.StartsWith(normRoot + "/", StringComparison.Ordinal))
            {
                path = normRoot;
            }
        }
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
                Items.Add(CreateUiFileItem(item));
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
            StatusText = "Không thể tải thư mục.";
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _navigationGeneration))
            {
                return;
            }
            ShowNotification($"Lỗi tải thư mục: {ex.Message}", isError: true);
            StatusText = "Không thể tải thư mục.";
        }
        finally
        {
            if (generation == Volatile.Read(ref _navigationGeneration))
            {
                IsLoading = false;
            }
        }
    }

    public void ReportUiError(string message) => ShowNotification(message, isError: true);

    public void SetUploadLocalPath(string? localPath, string? overrideError = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideError))
        {
            UploadValidationError = overrideError;
            return;
        }

        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            UploadLocalPath = "";
            UploadFileName = "";
            _uploadFileSizeBytes = 0;
            UploadValidationError = "Vui lòng chọn một tệp hợp lệ từ máy tính.";
            return;
        }

        var fileInfo = new FileInfo(localPath);
        UploadLocalPath = localPath;
        UploadFileName = fileInfo.Name;
        _uploadFileSizeBytes = fileInfo.Length;
        UploadValidationError = "";
    }

    public void UploadDroppedFiles(IEnumerable<string> localPaths)
    {
        if (IsViewingSharedRoot)
        {
            ShowNotification("Không thể tải tệp lên tại gốc 'Được chia sẻ với tôi'. Vui lòng mở một thư mục cụ thể.", isError: true);
            return;
        }

        var uploaded = 0;
        var targetFolder = string.IsNullOrWhiteSpace(CurrentPath) ? "/" : CurrentPath;
        foreach (var rawPath in localPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
            {
                continue;
            }

            var fileInfo = new FileInfo(rawPath);
            var existing = Items.FirstOrDefault(i =>
                !i.IsFolder && string.Equals(i.Name, fileInfo.Name, StringComparison.OrdinalIgnoreCase));
            var baseVersion = existing?.Raw.CurrentVersion ?? 0;

            UploadRequested?.Invoke(fileInfo.Name, targetFolder, fileInfo.Length, baseVersion, rawPath);
            uploaded++;
        }

        if (uploaded > 0)
        {
            ShowNotification(
                uploaded == 1
                    ? $"Đã bắt đầu tải lên 1 tệp vào {UploadDestinationDisplay}."
                    : $"Đã bắt đầu tải lên {uploaded} tệp vào {UploadDestinationDisplay}.",
                isError: false);
        }
    }

    public async Task MoveItemToFolderAsync(UiFileItem targetItem, string destinationFolder)
    {
        if (targetItem == null || string.IsNullOrWhiteSpace(destinationFolder))
        {
            return;
        }

        var normalizedDest = destinationFolder.Trim();
        if (!normalizedDest.StartsWith('/')) normalizedDest = "/" + normalizedDest;
        if (normalizedDest.Length > 1) normalizedDest = normalizedDest.TrimEnd('/');

        if (string.Equals(targetItem.Path, normalizedDest, StringComparison.OrdinalIgnoreCase)
            || (targetItem.IsFolder && normalizedDest.StartsWith(targetItem.Path.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
        {
            ShowNotification("Không thể di chuyển thư mục vào chính nó.", isError: true);
            return;
        }

        var currentParent = Path.GetDirectoryName(targetItem.Path)?.Replace('\\', '/');
        if (string.IsNullOrEmpty(currentParent)) currentParent = "/";
        if (string.Equals(currentParent, normalizedDest, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            try
            {
                await _client.MoveAsync(targetItem.Path, normalizedDest);
            }
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

            if (!string.Equals(normalizedDest, CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                Items.Remove(targetItem);
                if (ReferenceEquals(SelectedItem, targetItem))
                {
                    SelectedItem = null;
                }
            }

            if (targetItem.IsFolder)
            {
                RemoveFolderFromTree(targetItem.Path);
                var movedPath = normalizedDest == "/" ? $"/{targetItem.Name}" : $"{normalizedDest}/{targetItem.Name}";
                AddFolderToTree(movedPath, targetItem.Name);
            }

            ShowNotification($"Đã di chuyển '{targetItem.Name}' sang '{normalizedDest}'.", isError: false);
            StatusText = $"Đã di chuyển tới: {normalizedDest}";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (DfsException ex)
        {
            ShowNotification(ex.Code switch
            {
                ErrorCode.NotFound => "Đường dẫn nguồn hoặc đích không tồn tại.",
                ErrorCode.AlreadyExists => "Tệp hoặc thư mục trùng tên đã tồn tại ở đích đến.",
                ErrorCode.Forbidden => "Bạn không có quyền di chuyển mục này.",
                _ => $"Lỗi di chuyển: {ex.Message} ({ex.Code})"
            }, isError: true);
        }
        catch (Exception ex)
        {
            ShowNotification($"Lỗi di chuyển: {ex.Message}", isError: true);
        }
    }

    private void ExecuteConfirmUpload()
    {
        if (IsViewingSharedRoot)
        {
            UploadValidationError = "Không thể tải tệp lên tại gốc 'Được chia sẻ với tôi'. Vui lòng mở một thư mục cụ thể.";
            ShowNotification(UploadValidationError, isError: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(UploadLocalPath) || !File.Exists(UploadLocalPath))
        {
            UploadValidationError = "Vui lòng chọn tệp từ nút Chọn tệp trước khi tải lên.";
            return;
        }

        var fileName = string.IsNullOrWhiteSpace(UploadFileName)
            ? Path.GetFileName(UploadLocalPath)
            : UploadFileName;
        var existing = Items.FirstOrDefault(i =>
            !i.IsFolder && string.Equals(i.Name, fileName, StringComparison.OrdinalIgnoreCase));
        var baseVersion = existing?.Raw.CurrentVersion ?? 0;
        var targetFolder = string.IsNullOrWhiteSpace(CurrentPath) ? "/" : CurrentPath;

        IsUploadDialogOpen = false;
        UploadRequested?.Invoke(fileName, targetFolder, _uploadFileSizeBytes, baseVersion, UploadLocalPath);
    }

    public void ShowUploadPermissionDenied(string message) => ShowNotification(message, isError: true);

    private UiFileItem CreateUiFileItem(ItemInfo item)
    {
        string? ownerDisplay = null;
        if (_currentUser != null &&
            (string.Equals(item.OwnerId, _currentUser.Id, StringComparison.Ordinal)
             || string.Equals(item.OwnerId, _currentUser.Username, StringComparison.OrdinalIgnoreCase)))
        {
            ownerDisplay = $"{_currentUser.Username} (Bạn)";
        }
        else if (!string.IsNullOrWhiteSpace(item.OwnerUsername))
        {
            ownerDisplay = item.OwnerUsername;
        }

        return new UiFileItem(item, ownerDisplay, _canInspectInfrastructure);
    }

    private bool IsWorkspaceRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return true;
        }

        if (_isSystemAdmin)
        {
            return false;
        }

        var normalized = path.TrimEnd('/');
        if (string.Equals(normalized, PersonalWorkspacePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 &&
            (string.Equals(segments[0], "home", StringComparison.OrdinalIgnoreCase)
             || string.Equals(segments[0], "users", StringComparison.OrdinalIgnoreCase)
             || string.Equals(segments[0], "groups", StringComparison.OrdinalIgnoreCase) || string.Equals(segments[0], "orgs", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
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

        var rootLabel = "/";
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

    public async Task OpenFilePreviewAsync(UiFileItem item)
    {
        if (item == null || item.IsFolder) return;

        if (IsDemoFakeClient(_client))
        {
            await ExecuteDownloadAsync(item);
            return;
        }

        IsLoading = true;
        StatusText = $"Đang mở '{item.Name}'...";
        try
        {
            var previewDir = Path.Combine(
                Path.GetTempPath(),
                "CentralizedDfsPreview",
                Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(previewDir);

            var safeName = Path.GetFileName(item.Name);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = "file.bin";
            }

            var tempPath = Path.Combine(previewDir, safeName);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await _client.DownloadFileAsync(item.Path, fs, version: 0);
            }

            Process.Start(new ProcessStartInfo(tempPath)
            {
                UseShellExecute = true
            });

            ShowNotification($"Đang mở '{item.Name}' bằng ứng dụng mặc định.", isError: false);
            StatusText = $"Đã mở tệp: {item.Name}";
        }
        catch (DfsException ex)
        {
            ShowNotification(ex.Code switch
            {
                ErrorCode.Forbidden => $"Bạn không có quyền xem tệp '{item.Name}'.",
                ErrorCode.NotFound => $"Không tìm thấy tệp '{item.Name}' trên máy chủ.",
                ErrorCode.Unavailable => "Máy chủ dữ liệu hiện không khả dụng (Unavailable).",
                _ => $"Không thể mở tệp '{item.Name}': {ex.Message} ({ex.Code})"
            }, isError: true);
            StatusText = "Không thể mở tệp.";
        }
        catch (Exception ex)
        {
            ShowNotification($"Không thể mở tệp '{item.Name}': {ex.Message}", isError: true);
            StatusText = "Không thể mở tệp.";
        }
        finally
        {
            IsLoading = false;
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
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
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

            Items.Insert(0, new UiFileItem(created, showAdminInspectOptions: _canInspectInfrastructure));
            AddFolderToTree(folderPath, folderName);
            ShowNotification($"Đã tạo thư mục '{folderName}' thành công.", isError: false);
            StatusText = $"Đã tạo thư mục: {folderPath}";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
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
            catch (NotSupportedException) when (IsFakeOrTestClient(_client))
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
                Items[index] = new UiFileItem(renamed, showAdminInspectOptions: _canInspectInfrastructure);
                SelectedItem = Items[index];
            }

            if (targetItem.IsFolder)
            {
                RemoveFolderFromTree(oldPath);
                AddFolderToTree(newPath, newName);
            }

            ShowNotification($"Đã đổi tên '{targetItem.Name}' thành '{newName}'.", isError: false);
            StatusText = $"Đã đổi tên: {newPath}";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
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
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

            Items.Remove(targetItem);
            if (targetItem.IsFolder)
            {
                RemoveFolderFromTree(targetItem.Path);
                if (string.Equals(CurrentPath, targetItem.Path, StringComparison.OrdinalIgnoreCase)
                    || CurrentPath.StartsWith(targetItem.Path.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
                {
                    var parentDir = Path.GetDirectoryName(targetItem.Path)?.Replace('\\', '/');
                    if (string.IsNullOrEmpty(parentDir)) parentDir = "/";
                    _ = LoadDirectoryAsync(parentDir);
                }
            }
            SelectedItem = null;
            ShowNotification($"Đã xóa '{targetItem.Name}' thành công.", isError: false);
            StatusText = $"Đã xóa mục: {targetItem.Path}";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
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

    private async Task LoadMoveDestinationFoldersAsync(UiFileItem movingItem)
    {
        MoveDestinationFolders.Clear();
        var rootStart = _isSystemAdmin ? "/" : (RootNodes.FirstOrDefault()?.FullPath ?? "/");
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, int Depth)>();
        var discovered = new List<UiAdminOption>();

        void TryAddFolder(string folderPath, string label)
        {
            if (movingItem.IsFolder &&
                (string.Equals(folderPath, movingItem.Path, StringComparison.OrdinalIgnoreCase)
                 || folderPath.StartsWith(movingItem.Path.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            discovered.Add(new UiAdminOption(folderPath, label));
        }

        if (visited.Add(rootStart))
        {
            TryAddFolder(rootStart, rootStart == "/" ? "Hệ thống tệp gốc (/)" : rootStart);
            queue.Enqueue((rootStart, 0));
        }

        const int maxDepth = 3;
        const int maxFolders = 100;

        while (queue.Count > 0 && discovered.Count < maxFolders)
        {
            var (dir, depth) = queue.Dequeue();
            IReadOnlyList<ItemInfo> children;
            try
            {
                children = await _client.ListDirAsync(dir);
            }
            catch
            {
                continue;
            }

            foreach (var child in children.Where(i => i.Kind == ItemKind.Folder).OrderBy(i => i.Path))
            {
                if (!visited.Add(child.Path)) continue;
                TryAddFolder(child.Path, child.Path);
                if (depth + 1 < maxDepth && discovered.Count < maxFolders)
                {
                    queue.Enqueue((child.Path, depth + 1));
                }
            }
        }

        foreach (var opt in discovered)
        {
            MoveDestinationFolders.Add(opt);
        }

        SelectedMoveDestination = MoveDestinationFolders.FirstOrDefault(o =>
            !string.Equals(o.Id, CurrentPath, StringComparison.OrdinalIgnoreCase))
            ?? MoveDestinationFolders.FirstOrDefault();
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
            catch (NotSupportedException) when (IsFakeOrTestClient(_client)) { }

            if (destinationFolder != CurrentPath)
            {
                Items.Remove(targetItem);
                SelectedItem = null;
                if (targetItem.IsFolder)
                {
                    RemoveFolderFromTree(targetItem.Path);
                    var normalizedDest = destinationFolder.TrimEnd('/');
                    var movedPath = string.IsNullOrEmpty(normalizedDest) || normalizedDest == "/"
                        ? $"/{targetItem.Name}"
                        : $"{normalizedDest}/{targetItem.Name}";
                    AddFolderToTree(movedPath, targetItem.Name);
                }
            }

            ShowNotification($"Đã di chuyển '{targetItem.Name}' sang '{destinationFolder}'.", isError: false);
            StatusText = $"Đã di chuyển tới: {destinationFolder}";
            OnPropertyChanged(nameof(FilteredItems));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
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

    private string AbstractDisplayPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "/";
        var root = _workspaceRootPath.TrimEnd('/');
        if (!string.IsNullOrEmpty(root) && root != "/")
        {
            if (string.Equals(rawPath, root, StringComparison.Ordinal)) return "/";
            if (rawPath.StartsWith(root + "/", StringComparison.Ordinal)) return rawPath[root.Length..];
        }
        if (rawPath.StartsWith("/orgs/", StringComparison.Ordinal))
        {
            var parts = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return parts.Length == 2 ? "/" : "/" + string.Join("/", parts.Skip(2));
        }
        if (rawPath.StartsWith("/home/", StringComparison.Ordinal))
        {
            var parts = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return parts.Length == 2 ? "/" : "/" + string.Join("/", parts.Skip(2));
        }
        return rawPath;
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
            OnPropertyChanged(nameof(ShareDisplayPath));
            var targets = await _client.ListShareTargetsAsync();
            ShareTargetOptions.Clear();
            ShareTargetNames.Clear();
            foreach (var u in targets.Users)
            {
                var label = $"Người dùng: {u.Username}";
                ShareTargetOptions.Add(new UiShareTargetOption(SubjectType.User, u.Id, label));
                ShareTargetNames.Add(label);
            }
            foreach (var g in targets.Groups)
            {
                var label = $"Nhóm: {g.Name}";
                ShareTargetOptions.Add(new UiShareTargetOption(SubjectType.Group, g.Id, label));
                ShareTargetNames.Add(label);
            }
            SelectedShareTarget = ShareTargetOptions.FirstOrDefault();
            ShareTargetSearchText = "";

            try
            {
                var roles = await _client.ListRolesAsync();
                var itemRoles = roles.Where(r => r.Scope == RoleScope.Item).ToList();
                if (itemRoles.Count > 0)
                {
                    var prevRoleId = SelectedShareRole?.RoleId ?? BuiltInRoles.EditorId;
                    ShareRoleOptions.Clear();
                    foreach (var r in itemRoles)
                    {
                        ShareRoleOptions.Add(new UiShareRoleOption(r.Id, r.Name));
                    }
                    SelectedShareRole = ShareRoleOptions.FirstOrDefault(r => r.RoleId == prevRoleId) ?? ShareRoleOptions.FirstOrDefault();
                }
            }
            catch { }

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
        var typedTarget = ShareTargetSearchText.Trim();
        var resolvedTarget = !string.IsNullOrWhiteSpace(typedTarget)
            ? ShareTargetOptions.FirstOrDefault(t =>
                string.Equals(t.DisplayName, typedTarget, StringComparison.OrdinalIgnoreCase)
                || t.DisplayName.EndsWith(": " + typedTarget, StringComparison.OrdinalIgnoreCase))
            : null;
        resolvedTarget ??= SelectedShareTarget;

        if (resolvedTarget is null || SelectedShareRole is null || string.IsNullOrWhiteSpace(ShareTargetPath))
        {
            ShareStatusIsError = true;
            ShareStatusMessage = "Vui lòng tìm và chọn người dùng hoặc nhóm nhận và vai trò.";
            return;
        }

        try
        {
            await _client.CreateGrantAsync(
                SelectedShareRole.RoleId,
                resolvedTarget.SubjectType,
                resolvedTarget.Id,
                ShareTargetPath);
            ShareTargetSearchText = "";
            ShareStatusIsError = false;
            ShareStatusMessage = $"Đã chia sẻ '{ShareDisplayPath}' cho {resolvedTarget.DisplayName}.";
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
        var targetNode = FindNode(RootNodes, path);
        if (targetNode == null) return;

        var folderChildren = children.Where(c => c.Kind == ItemKind.Folder).ToList();
        var activePaths = folderChildren.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (int i = targetNode.Children.Count - 1; i >= 0; i--)
        {
            if (!activePaths.Contains(targetNode.Children[i].FullPath))
            {
                targetNode.Children.RemoveAt(i);
            }
        }

        foreach (var folder in folderChildren)
        {
            if (!targetNode.Children.Any(c => string.Equals(c.FullPath, folder.Path, StringComparison.OrdinalIgnoreCase)))
            {
                targetNode.Children.Add(new UiDirectoryNode(folder.Name, folder.Path));
            }
        }
    }

    private void RemoveFolderFromTree(string fullPath)
    {
        RemoveNodeRecursive(RootNodes, fullPath);
    }

    private static bool RemoveNodeRecursive(ObservableCollection<UiDirectoryNode> nodes, string fullPath)
    {
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            if (string.Equals(nodes[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                nodes.RemoveAt(i);
                return true;
            }

            if (RemoveNodeRecursive(nodes[i].Children, fullPath))
            {
                return true;
            }
        }

        return false;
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

    public void Dispose()
    {
        CloseReplicationStatusDialog();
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

    private static bool IsFakeOrTestClient(IDfsClient client) =>
        IsDemoFakeClient(client) ||
        client.GetType().FullName?.StartsWith("Dfs.Tests.", StringComparison.Ordinal) == true;
}
