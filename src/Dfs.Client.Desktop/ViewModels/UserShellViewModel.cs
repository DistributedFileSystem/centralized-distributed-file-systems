using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class UserShellViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private readonly Task _initializationTask;
    private string _activeTab = "files";
    private object _currentPage;
    private WorkspaceInfo? _workspace;

    public UserRef CurrentUser { get; }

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
        : (_workspace?.IsAdmin == true ? "Admin Root (/)" : "Đang tải dung lượng...");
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
    public ICommand LogoutCommand { get; }

    public UserShellViewModel(IDfsClient client, UserRef user, Action onLogout)
    {
        _client = client;
        CurrentUser = user;
        _onLogout = onLogout;

        FileBrowserVm = new FileBrowserViewModel(_client);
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
        FileBrowserVm.WorkspaceMutated = () => _ = RefreshQuotaAsync();
        TransferManagerVm.TransferCompleted = () => _ = RefreshQuotaAsync();

        _currentPage = FileBrowserVm;

        NavigateFilesCommand = new RelayCommand(async () =>
        {
            ActiveTab = "files";
            CurrentPage = FileBrowserVm;
            await FileBrowserVm.EnterWorkspaceModeAsync();
            await RefreshQuotaAsync();
        });

        NavigateSharedCommand = new RelayCommand(async () =>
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
            OnPropertyChanged(nameof(HasQuota));
            OnPropertyChanged(nameof(QuotaProgressPercent));
            OnPropertyChanged(nameof(QuotaText));
            OnPropertyChanged(nameof(QuotaBarColor));
        }
        catch
        {
            // Keep existing workspace state if quota query is temporarily unavailable.
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
