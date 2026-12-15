using System;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class UserShellViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private readonly Action? _onSwitchToAdminShell;
    private string _activeTab = "files";
    private object _currentPage;

    public UserRef CurrentUser { get; }
    public bool IsSystemAdmin { get; }
    public string RoleBadgeText { get; }
    public string DisplayRoleBadgeText => IsSystemAdmin
        ? "Quản trị viên"
        : (string.Equals(RoleBadgeText, "AUDITOR", StringComparison.OrdinalIgnoreCase) ? "Kiểm toán viên" : "Thành viên");
    public bool CanSwitchToAdmin { get; }

    public string ActiveTab
    {
        get => _activeTab;
        set
        {
            if (SetProperty(ref _activeTab, value))
            {
                OnPropertyChanged(nameof(IsFilesTab));
                OnPropertyChanged(nameof(IsTransfersTab));
                OnPropertyChanged(nameof(FilesButtonBackground));
                OnPropertyChanged(nameof(TransfersButtonBackground));
            }
        }
    }

    public bool IsFilesTab => _activeTab == "files";
    public bool IsTransfersTab => _activeTab == "transfers";
    public string FilesButtonBackground => IsFilesTab ? "#0284C7" : "Transparent";
    public string TransfersButtonBackground => IsTransfersTab ? "#0284C7" : "Transparent";

    public object CurrentPage
    {
        get => _currentPage;
        set => SetProperty(ref _currentPage, value);
    }

    public FileBrowserViewModel FileBrowserVm { get; }
    public TransferManagerViewModel TransferManagerVm { get; }

    public ICommand NavigateFilesCommand { get; }
    public ICommand NavigateTransfersCommand { get; }
    public ICommand SwitchToAdminCommand { get; }
    public ICommand LogoutCommand { get; }

    public UserShellViewModel(
        IDfsClient client,
        UserRef user,
        Action onLogout,
        bool isSystemAdmin = false,
        string roleBadgeText = "USER",
        bool canSwitchToAdmin = false,
        Action? onSwitchToAdminShell = null,
        bool? canInspectInfrastructure = null)
    {
        _client = client;
        CurrentUser = user;
        _onLogout = onLogout;
        IsSystemAdmin = isSystemAdmin;
        RoleBadgeText = string.IsNullOrWhiteSpace(roleBadgeText) ? "USER" : roleBadgeText;
        CanSwitchToAdmin = canSwitchToAdmin && onSwitchToAdminShell is not null;
        _onSwitchToAdminShell = onSwitchToAdminShell;

        var inspectInfra = canInspectInfrastructure ?? (isSystemAdmin || canSwitchToAdmin);
        FileBrowserVm = new FileBrowserViewModel(_client, user, isSystemAdmin, onSwitchToAdminShell, inspectInfra);
        TransferManagerVm = new TransferManagerViewModel(_client);

        FileBrowserVm.DownloadRequested = item =>
        {
            TransferManagerVm.QueueNewDownload(item.Path, item.Name, item.Raw.Size);
        };
        FileBrowserVm.DownloadVersionRequested = (path, localFileName, size, version) =>
        {
            TransferManagerVm.QueueNewDownload(path, localFileName, size, version);
        };
        FileBrowserVm.DownloadToPathRequested = (path, localFileName, size, version, localFilePath) =>
        {
            TransferManagerVm.QueueNewDownload(path, localFileName, size, version, localFilePath);
        };
        FileBrowserVm.UploadRequested = (fileName, destinationFolder, sizeBytes, baseVersion, localFilePath) =>
        {
            TransferManagerVm.QueueNewUpload(fileName, destinationFolder, sizeBytes, baseVersion, localFilePath);
        };
        FileBrowserVm.NavigateToTransfersRequested = NavigateToTransfers;

        _currentPage = FileBrowserVm;

        NavigateFilesCommand = new RelayCommand(async () =>
        {
            ActiveTab = "files";
            CurrentPage = FileBrowserVm;
            await FileBrowserVm.LoadDirectoryAsync(FileBrowserVm.CurrentPath);
        });

        NavigateTransfersCommand = new RelayCommand(NavigateToTransfers);

        SwitchToAdminCommand = new RelayCommand(() => _onSwitchToAdminShell?.Invoke());
        LogoutCommand = new RelayCommand(() => _onLogout());

        _ = FileBrowserVm.LoadInitialWorkspaceAsync();
    }

    private void NavigateToTransfers()
    {
        ActiveTab = "transfers";
        CurrentPage = TransferManagerVm;
    }
}
