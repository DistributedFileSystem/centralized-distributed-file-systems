using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class ReplicationStatusViewModel : ViewModelBase, IDisposable
{
    private readonly IDfsClient _client;
    private readonly string _fileId;
    private readonly string _filePath;
    private readonly string _fileName;
    private readonly int _requestedVersion;
    private readonly Action _onClose;
    private readonly object _loadLock = new();

    private CancellationTokenSource? _activeCts;
    private Task? _activeLoadTask;
    private bool _isDisposed;

    private bool _isLoading;
    private bool _hasData;
    private string _errorMessage = "";
    private ReplicationFilterMode _filterMode = ReplicationFilterMode.All;

    private int _resolvedVersion;
    private long _fileSize;
    private int _replicationFactor;
    private bool _allowSameHostReplicas;
    private ReplicationHealth _overallStatus = ReplicationHealth.Healthy;
    private int _healthyChunks;
    private int _underReplicatedChunks;
    private int _unavailableChunks;
    private int _overReplicatedChunks;

    private readonly List<UiReplicationChunkItem> _allChunks = [];

    public ObservableCollection<UiReplicationChunkItem> FilteredChunks { get; } = [];

    public string FileId => _fileId;
    public string FilePath => _filePath;
    public string FileName => _fileName;
    public string Title => $"TRẠNG THÁI NHÂN BẢN DỮ LIỆU: {_filePath}";

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsEmptyChunks));
                RefreshCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasData
    {
        get => _hasData;
        private set
        {
            if (SetProperty(ref _hasData, value))
            {
                OnPropertyChanged(nameof(IsEmptyChunks));
            }
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(IsEmptyChunks));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);
    public bool IsEmptyChunks => HasData && !IsLoading && !HasError && FilteredChunks.Count == 0;

    public int ResolvedVersion
    {
        get => _resolvedVersion;
        private set
        {
            if (SetProperty(ref _resolvedVersion, value))
            {
                OnPropertyChanged(nameof(VersionText));
                OnPropertyChanged(nameof(FileHeaderSummary));
            }
        }
    }

    public long FileSize
    {
        get => _fileSize;
        private set
        {
            if (SetProperty(ref _fileSize, value))
            {
                OnPropertyChanged(nameof(FormattedSize));
                OnPropertyChanged(nameof(FileHeaderSummary));
            }
        }
    }

    public int ReplicationFactor
    {
        get => _replicationFactor;
        private set
        {
            if (SetProperty(ref _replicationFactor, value))
            {
                OnPropertyChanged(nameof(TargetReplicationText));
                OnPropertyChanged(nameof(FileHeaderSummary));
                OnPropertyChanged(nameof(OverallSummaryText));
            }
        }
    }

    public bool AllowSameHostReplicas
    {
        get => _allowSameHostReplicas;
        private set
        {
            if (SetProperty(ref _allowSameHostReplicas, value))
            {
                OnPropertyChanged(nameof(PlacementPolicyText));
            }
        }
    }

    public ReplicationHealth OverallStatus
    {
        get => _overallStatus;
        private set
        {
            if (SetProperty(ref _overallStatus, value))
            {
                OnPropertyChanged(nameof(OverallHealthLabel));
                OnPropertyChanged(nameof(OverallHealthBackground));
                OnPropertyChanged(nameof(OverallHealthForeground));
                OnPropertyChanged(nameof(OverallHealthBorder));
                OnPropertyChanged(nameof(OverallSummaryText));
            }
        }
    }

    public int HealthyChunks
    {
        get => _healthyChunks;
        private set
        {
            if (SetProperty(ref _healthyChunks, value))
            {
                OnPropertyChanged(nameof(HealthyFilterText));
                OnPropertyChanged(nameof(OverallSummaryText));
            }
        }
    }

    public int UnderReplicatedChunks
    {
        get => _underReplicatedChunks;
        private set
        {
            if (SetProperty(ref _underReplicatedChunks, value))
            {
                OnPropertyChanged(nameof(MissingReplicasFilterText));
                OnPropertyChanged(nameof(OverallSummaryText));
            }
        }
    }

    public int UnavailableChunks
    {
        get => _unavailableChunks;
        private set
        {
            if (SetProperty(ref _unavailableChunks, value))
            {
                OnPropertyChanged(nameof(MissingReplicasFilterText));
                OnPropertyChanged(nameof(OverallSummaryText));
            }
        }
    }

    public int OverReplicatedChunks
    {
        get => _overReplicatedChunks;
        private set
        {
            if (SetProperty(ref _overReplicatedChunks, value))
            {
                OnPropertyChanged(nameof(OverallSummaryText));
            }
        }
    }

    public int TotalChunksCount => _allChunks.Count;
    public string VersionText => _resolvedVersion > 0 ? $"v{_resolvedVersion}" : "-";
    public string FormattedSize => UiReplicationChunkItem.FormatBytes(_fileSize);
    public string ChunkCountText => $"{TotalChunksCount} chunks";
    public string TargetReplicationText => $"Replication Factor mục tiêu: {_replicationFactor}";

    public string FileHeaderSummary => HasData
        ? $"Tệp tin: {_fileName} (Version: {VersionText} | {FormattedSize} | {ChunkCountText} | {TargetReplicationText})"
        : $"Tệp tin: {_fileName}";

    public string PlacementPolicyText => _allowSameHostReplicas
        ? "Chính sách placement: Cho phép nhiều bản sao trên cùng host (khác port)."
        : "Chính sách placement: Mỗi bản sao phải nằm trên một host/laptop khác nhau.";

    public string OverallHealthLabel => OverallStatus switch
    {
        ReplicationHealth.Healthy => "HEALTHY",
        ReplicationHealth.UnderReplicated => "UNDER-REPLICATED",
        ReplicationHealth.Unavailable => "UNAVAILABLE",
        ReplicationHealth.OverReplicated => "OVER-REPLICATED",
        _ => OverallStatus.ToString().ToUpperInvariant()
    };

    public string OverallHealthBackground => OverallStatus switch
    {
        ReplicationHealth.Healthy => "#DCFCE7",
        ReplicationHealth.UnderReplicated => "#FEF3C7",
        ReplicationHealth.Unavailable => "#FEE2E2",
        ReplicationHealth.OverReplicated => "#E0F2FE",
        _ => "#F1F5F9"
    };

    public string OverallHealthForeground => OverallStatus switch
    {
        ReplicationHealth.Healthy => "#166534",
        ReplicationHealth.UnderReplicated => "#92400E",
        ReplicationHealth.Unavailable => "#991B1B",
        ReplicationHealth.OverReplicated => "#0369A1",
        _ => "#475569"
    };

    public string OverallHealthBorder => OverallStatus switch
    {
        ReplicationHealth.Healthy => "#86EFAC",
        ReplicationHealth.UnderReplicated => "#FCD34D",
        ReplicationHealth.Unavailable => "#FCA5A5",
        ReplicationHealth.OverReplicated => "#7DD3FC",
        _ => "#CBD5E1"
    };

    public string OverallSummaryText => OverallStatus switch
    {
        ReplicationHealth.Healthy => TotalChunksCount == 0
            ? "Tệp rỗng (0 chunk)."
            : $"Tất cả {TotalChunksCount} chunk đều đạt mục tiêu {_replicationFactor} bản sao.",
        ReplicationHealth.UnderReplicated => "Có chunk đang thiếu bản sao khỏe mạnh so với mục tiêu.",
        ReplicationHealth.Unavailable => "Cảnh báo: có chunk không còn bản sao khả dụng.",
        ReplicationHealth.OverReplicated => "Có chunk đang vượt quá số bản sao mục tiêu.",
        _ => $"{TotalChunksCount} chunk."
    };

    public ReplicationFilterMode FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                OnPropertyChanged(nameof(IsAllFilter));
                OnPropertyChanged(nameof(IsHealthyFilter));
                OnPropertyChanged(nameof(IsMissingReplicasFilter));
                ApplyFilter();
            }
        }
    }

    public bool IsAllFilter => _filterMode == ReplicationFilterMode.All;
    public bool IsHealthyFilter => _filterMode == ReplicationFilterMode.Healthy;
    public bool IsMissingReplicasFilter => _filterMode == ReplicationFilterMode.MissingReplicas;

    public string AllFilterText => $"Tất cả ({TotalChunksCount})";
    public string HealthyFilterText => $"Đủ bản sao ({_healthyChunks})";
    public string MissingReplicasFilterText => $"Thiếu bản sao ({_underReplicatedChunks + _unavailableChunks})";

    public string ContextNoteText =>
        "Read Fallback: Khi đọc chunk, client tự động chuyển sang bản sao khỏe tiếp theo nếu Data Server đầu tiên mất kết nối hoặc sai SHA-256. " +
        "Các chunk thiếu bản sao sẽ được Repair Manager tự động sao chép bù sang node khỏe mạnh khi khả dụng.";

    public AsyncRelayCommand RefreshCommand { get; }
    public ICommand FilterAllCommand { get; }
    public ICommand FilterHealthyCommand { get; }
    public ICommand FilterMissingReplicasCommand { get; }
    public ICommand CloseCommand { get; }

    public ReplicationStatusViewModel(
        IDfsClient client,
        string fileId,
        string filePath,
        string fileName,
        Action onClose,
        int version = 0)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _fileId = fileId ?? throw new ArgumentNullException(nameof(fileId));
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _fileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
        _onClose = onClose ?? throw new ArgumentNullException(nameof(onClose));
        _requestedVersion = version;

        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => !IsLoading);
        FilterAllCommand = new RelayCommand(() => FilterMode = ReplicationFilterMode.All);
        FilterHealthyCommand = new RelayCommand(() => FilterMode = ReplicationFilterMode.Healthy);
        FilterMissingReplicasCommand = new RelayCommand(() => FilterMode = ReplicationFilterMode.MissingReplicas);
        CloseCommand = new RelayCommand(Close);
    }

    public Task LoadAsync()
    {
        CancellationTokenSource cts;
        TaskCompletionSource tcs;

        lock (_loadLock)
        {
            if (_isDisposed)
            {
                return Task.CompletedTask;
            }

            if (_activeLoadTask is not null &&
                !_activeLoadTask.IsCompleted &&
                _activeCts is { IsCancellationRequested: false })
            {
                return _activeLoadTask;
            }

            _activeCts = new CancellationTokenSource();
            cts = _activeCts;

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeLoadTask = tcs.Task;
        }

        _ = ExecuteLoadAsync(cts, tcs);
        return tcs.Task;
    }

    private async Task ExecuteLoadAsync(CancellationTokenSource cts, TaskCompletionSource tcs)
    {
        var isCurrent = false;

        try
        {
            if (cts.IsCancellationRequested || IsDisposed())
            {
                return;
            }

            IsLoading = true;
            ErrorMessage = "";

            var response = await _client.GetReplicationStatusAsync(_fileId, _requestedVersion, cts.Token);
            if (cts.IsCancellationRequested || IsDisposed())
            {
                return;
            }

            ApplySnapshot(response);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsDisposed())
        {
            // Dialog closed or cancelled: do not surface cancellation as an error.
        }
        catch (DfsException ex)
        {
            if (!cts.IsCancellationRequested && !IsDisposed())
            {
                ClearSnapshot();
                ErrorMessage = MapDfsError(ex.Code);
            }
        }
        catch (Exception)
        {
            if (!cts.IsCancellationRequested && !IsDisposed())
            {
                ClearSnapshot();
                ErrorMessage = "Không thể kết nối tới Metadata Server hoặc đã xảy ra lỗi khi tải trạng thái nhân bản.";
            }
        }
        finally
        {
            lock (_loadLock)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                    _activeLoadTask = null;
                    isCurrent = true;
                }
            }

            cts.Dispose();
            if (isCurrent)
            {
                IsLoading = false;
            }

            tcs.TrySetResult();
        }
    }

    private bool IsDisposed()
    {
        lock (_loadLock)
        {
            return _isDisposed;
        }
    }

    private void ApplySnapshot(ReplicationStatusResponse response)
    {
        _allChunks.Clear();
        foreach (var chunk in response.Chunks)
        {
            _allChunks.Add(new UiReplicationChunkItem(chunk));
        }

        ResolvedVersion = response.Version;
        FileSize = response.Item.Size;
        ReplicationFactor = response.ReplicationFactor;
        AllowSameHostReplicas = response.AllowSameHostReplicas;
        OverallStatus = response.Status;
        HealthyChunks = response.HealthyChunks;
        UnderReplicatedChunks = response.UnderReplicatedChunks;
        UnavailableChunks = response.UnavailableChunks;
        OverReplicatedChunks = response.OverReplicatedChunks;

        HasData = true;
        OnPropertyChanged(nameof(TotalChunksCount));
        OnPropertyChanged(nameof(ChunkCountText));
        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(FileHeaderSummary));
        OnPropertyChanged(nameof(OverallSummaryText));
        ApplyFilter();
    }

    private void ClearSnapshot()
    {
        _allChunks.Clear();
        FilteredChunks.Clear();
        HasData = false;
        ResolvedVersion = 0;
        FileSize = 0;
        ReplicationFactor = 0;
        AllowSameHostReplicas = false;
        OverallStatus = ReplicationHealth.Healthy;
        HealthyChunks = 0;
        UnderReplicatedChunks = 0;
        UnavailableChunks = 0;
        OverReplicatedChunks = 0;
        OnPropertyChanged(nameof(TotalChunksCount));
        OnPropertyChanged(nameof(ChunkCountText));
        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(FileHeaderSummary));
        OnPropertyChanged(nameof(OverallSummaryText));
    }

    private void ApplyFilter()
    {
        FilteredChunks.Clear();
        IEnumerable<UiReplicationChunkItem> items = _filterMode switch
        {
            ReplicationFilterMode.Healthy => _allChunks.Where(c => c.Status == ReplicationHealth.Healthy),
            ReplicationFilterMode.MissingReplicas => _allChunks.Where(c =>
                c.Status is ReplicationHealth.UnderReplicated or ReplicationHealth.Unavailable),
            _ => _allChunks
        };

        foreach (var item in items)
        {
            FilteredChunks.Add(item);
        }

        OnPropertyChanged(nameof(IsEmptyChunks));
    }

    public void CancelPendingLoad()
    {
        lock (_loadLock)
        {
            _activeCts?.Cancel();
        }
    }

    private void Close()
    {
        CancelPendingLoad();
        _onClose();
    }

    public void Dispose()
    {
        lock (_loadLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _activeCts?.Cancel();
        }
    }

    private static string MapDfsError(ErrorCode code) => code switch
    {
        ErrorCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
        ErrorCode.Forbidden => "Bạn không có quyền đọc tệp tin này.",
        ErrorCode.NotFound => "Tệp tin hoặc phiên bản không còn tồn tại.",
        ErrorCode.BadRequest => "Yêu cầu kiểm tra trạng thái nhân bản không hợp lệ.",
        ErrorCode.Unavailable => "Không thể kết nối tới Metadata Server.",
        ErrorCode.NotLeader => "Không thể tìm được Metadata Leader hiện tại. Vui lòng thử lại sau.",
        _ => "Không thể tải trạng thái nhân bản của tệp tin. Vui lòng thử lại."
    };
}
