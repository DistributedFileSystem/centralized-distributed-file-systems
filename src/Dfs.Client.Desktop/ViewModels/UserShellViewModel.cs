using System;
using System.Windows.Input;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class UserShellViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private readonly Action _onLogout;
    private string _activeTab = "files";
    private object _currentPage;

    public UserRef CurrentUser { get; }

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

        _currentPage = FileBrowserVm;

        NavigateFilesCommand = new RelayCommand(async () =>
        {
            ActiveTab = "files";
            CurrentPage = FileBrowserVm;
            await FileBrowserVm.LoadDirectoryAsync(FileBrowserVm.CurrentPath);
        });

        NavigateTransfersCommand = new RelayCommand(() =>
        {
            ActiveTab = "transfers";
            CurrentPage = TransferManagerVm;
        });

        LogoutCommand = new RelayCommand(() => _onLogout());

        _ = FileBrowserVm.LoadDirectoryAsync("/projects");
    }
}
