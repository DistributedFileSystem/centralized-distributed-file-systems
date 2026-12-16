using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class UserShellViewModel : ViewModelBase, IDisposable
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private readonly Action? _onSwitchToAdminShell;
    private readonly Task _initializationTask;
    private string _activeTab = "files";
    private object _currentPage;
    private WorkspaceInfo? _workspace;
    private bool _quotaLoadFailed;

    public UserRef CurrentUser { get; }
    public bool IsSystemAdmin { get; }
    public string RoleBadgeText { get; }
    public bool CanSwitchToAdmin { get; }

    public string ActiveTab
    {
        get => _activeTab;
        set
        {
            if (SetProperty(ref _activeTab, value))
            {
                OnPropertyChanged(nameof(IsFilesTab));
                OnPropertyChanged(nameof(IsSharedTab));
                OnPropertyChanged(nameof(IsTransfersTab));
                OnPropertyChanged(nameof(FilesButtonBackground));
                OnPropertyChanged(nameof(SharedButtonBackground));
                OnPropertyChanged(nameof(TransfersButtonBackground));
            }
        }
    }

    public bool IsFilesTab => _activeTab == "files";
    public bool IsSharedTab => _activeTab == "shared";
    public bool IsTransfersTab => _activeTab == "transfers";
    public string FilesButtonBackground => IsFilesTab ? "#0284C7" : "Transparent";
    public string SharedButtonBackground => IsSharedTab ? "#0284C7" : "Transparent";
    public string TransfersButtonBackground => IsTransfersTab ? "#0284C7" : "Transparent";

    public bool HasQuota => _workspace is { QuotaLimitBytes: > 0 };
    public double QuotaProgressPercent => _workspace is { QuotaLimitBytes: > 0 } ws
        ? Math.Clamp((ws.UsedBytes + ws.PendingBytes) * 100.0 / ws.QuotaLimitBytes, 0.0, 100.0)
        : 0.0;
    public string QuotaText => _workspace is { QuotaLimitBytes: > 0 } ws
        ? $"{FormatSize(ws.UsedBytes)} / {FormatSize(ws.QuotaLimitBytes)}" +
          (ws.PendingBytes > 0 ? $" (+{FormatSize(ws.PendingBytes)} đang tải)" : "")
        : (_workspace?.IsAdmin == true
            ? "Admin Root (/)"
            : (_quotaLoadFailed ? "Không thể tải dung lượng" : "Đang tải dung lượng..."));
    public string QuotaBarColor => QuotaProgressPercent >= 95 ? "#EF4444" : (QuotaProgressPercent >= 80 ? "#F59E0B" : "#38BDF8");

    public object CurrentPage
    {
        get => _currentPage;
        set => SetProperty(ref _currentPage, value);
    }

    public FileBrowserViewModel FileBrowserVm { get; }
    public TransferManagerViewModel TransferManagerVm { get; }

    public ICommand NavigateFilesCommand { get; }
    public ICommand NavigateSharedCommand { get; }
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
        TransferManagerVm.UploadPermissionDenied = FileBrowserVm.ShowUploadPermissionDenied;
        FileBrowserVm.WorkspaceMutated = () => _ = RefreshQuotaAsync();
        TransferManagerVm.TransferCompleted = () =>
        {
            _ = RefreshQuotaAsync();
            var completed = TransferManagerVm.LastCompletedTransfer;
            if (completed is { Direction: "Upload" } && IsUploadInCurrentDirectory(completed.DestinationPath, FileBrowserVm.CurrentPath))
            {
                _ = FileBrowserVm.LoadDirectoryAsync(FileBrowserVm.CurrentPath);
            }
        };

        _currentPage = FileBrowserVm;

        NavigateFilesCommand = new AsyncRelayCommand(async () =>
        {
            ActiveTab = "files";
            CurrentPage = FileBrowserVm;
            await FileBrowserVm.EnterWorkspaceModeAsync();
            await RefreshQuotaAsync();
        });

        NavigateSharedCommand = new AsyncRelayCommand(async () =>
        {
            ActiveTab = "shared";
            CurrentPage = FileBrowserVm;
            await FileBrowserVm.EnterSharedModeAsync();
        });

        NavigateTransfersCommand = new RelayCommand(() =>
        {
            ActiveTab = "transfers";
            CurrentPage = TransferManagerVm;
        });

        SwitchToAdminCommand = new RelayCommand(() => _onSwitchToAdminShell?.Invoke());
        LogoutCommand = new RelayCommand(() => _onLogout());

        _initializationTask = InitializeWorkspaceAsync();
    }

    internal Task InitializationTask => _initializationTask;

    private async Task InitializeWorkspaceAsync()
    {
        await RefreshQuotaAsync();
        var root = _workspace?.HomePath;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = $"/home/{CurrentUser.Username}";
        }
        FileBrowserVm.SetWorkspaceRoot(root, _workspace?.IsAdmin == true);
        TransferManagerVm.NewUploadPath = root;
        await FileBrowserVm.LoadDirectoryAsync(root);
    }

    public async Task RefreshQuotaAsync()
    {
        try
        {
            _workspace = await _client.GetWorkspaceInfoAsync();
            _quotaLoadFailed = false;
            OnPropertyChanged(nameof(HasQuota));
            OnPropertyChanged(nameof(QuotaProgressPercent));
            OnPropertyChanged(nameof(QuotaText));
            OnPropertyChanged(nameof(QuotaBarColor));
        }
        catch
        {
            _quotaLoadFailed = true;
            OnPropertyChanged(nameof(QuotaText));
        }
    }

    private static bool IsUploadInCurrentDirectory(string? destinationFilePath, string? currentPath)
    {
        if (string.IsNullOrWhiteSpace(destinationFilePath) || string.IsNullOrWhiteSpace(currentPath))
        {
            return false;
        }

        var normalizedDest = destinationFilePath.Replace('\\', '/').TrimEnd('/');
        var lastSlash = normalizedDest.LastIndexOf('/');
        var parentDir = lastSlash <= 0 ? "/" : normalizedDest[..lastSlash];

        var normalizedCurrent = currentPath.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normalizedCurrent)) normalizedCurrent = "/";

        return string.Equals(parentDir, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        TransferManagerVm.Dispose();
        FileBrowserVm.Dispose();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
