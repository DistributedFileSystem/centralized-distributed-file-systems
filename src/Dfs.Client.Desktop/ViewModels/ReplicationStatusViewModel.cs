using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Threading;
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
    private readonly object _uiStateLock = new();

    private LoadRequest? _activeRequest;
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
                OnPropertyChanged(nameof(DisplayOverallHealthLabel));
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
        ? "Chính sách phân bổ: Cho phép nhiều bản sao trên cùng máy vật lý (khác cổng dịch vụ)."
        : "Chính sách phân bổ: Mỗi bản sao phải đặt trên một máy khác nhau để chống lỗi phần cứng.";

    public string OverallHealthLabel => OverallStatus switch
    {
        ReplicationHealth.Healthy => "HEALTHY",
        ReplicationHealth.UnderReplicated => "UNDER-REPLICATED",
        ReplicationHealth.Unavailable => "UNAVAILABLE",
        ReplicationHealth.OverReplicated => "OVER-REPLICATED",
        _ => OverallStatus.ToString().ToUpperInvariant()
    };

    public string DisplayOverallHealthLabel => OverallStatus switch
    {
        ReplicationHealth.Healthy => "AN TOÀN (ĐỦ BẢN SAO)",
        ReplicationHealth.UnderReplicated => "THIẾU BẢN SAO",
        ReplicationHealth.Unavailable => "KHÔNG KHẢ DỤNG",
        ReplicationHealth.OverReplicated => "DƯ BẢN SAO",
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
        "Cơ chế an toàn: Khi tải tệp, nếu một máy chủ lưu trữ gặp sự cố hoặc dữ liệu sai lệch, hệ thống tự động chuyển sang đọc từ bản sao khỏe mạnh còn lại và tự động sao chép bù khi có máy mới khả dụng.";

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
        var (task, newRequest) = ExecuteUnderUiStateLock<(Task Task, LoadRequest? NewRequest)>(() =>
        {
            lock (_loadLock)
            {
                if (_isDisposed)
                {
                    return (Task.CompletedTask, null);
                }

                if (_activeRequest is { IsCancelled: false } active &&
                    !active.Tcs.Task.IsCompleted)
                {
                    return (active.Tcs.Task, null);
                }

                var created = new LoadRequest();
                _activeRequest = created;
                return (created.Tcs.Task, created);
            }
        });

        if (newRequest is not null)
        {
            _ = ExecuteLoadAsync(newRequest);
        }

        return task;
    }

    // Test-only hooks for deterministic concurrency testing.
    internal Func<Task>? BeforeApplyUiStateAsync { get; set; }
    internal Action? OnAfterCurrentRequestVerified { get; set; }
    internal Action? OnUiStateLockContended { get; set; }

    private async Task ExecuteLoadAsync(LoadRequest request)
    {
        try
        {
            var canStart = false;
            await RunOnUiThreadAsync(() =>
            {
                lock (_uiStateLock)
                {
                    if (!IsCurrentRequest(request))
                    {
                        return;
                    }

                    canStart = true;
                    IsLoading = true;
                    ErrorMessage = "";
                }
            }).ConfigureAwait(false);

            if (!canStart)
            {
                return;
            }

            var response = await _client.GetReplicationStatusAsync(_fileId, _requestedVersion, request.Cts.Token);
            if (BeforeApplyUiStateAsync is not null)
            {
                await BeforeApplyUiStateAsync();
            }

            await ApplyUiUpdateIfCurrentAsync(request, () => ApplySnapshot(response)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsCancelledOrDisposed(request))
        {
            // Dialog closed or cancelled: do not surface cancellation as an error.
        }
        catch (DfsException ex)
        {
            if (BeforeApplyUiStateAsync is not null)
            {
                await BeforeApplyUiStateAsync();
            }

            await ApplyUiUpdateIfCurrentAsync(request, () =>
            {
                ClearSnapshot();
                ErrorMessage = MapDfsError(ex.Code);
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (BeforeApplyUiStateAsync is not null)
            {
                await BeforeApplyUiStateAsync();
            }

            await ApplyUiUpdateIfCurrentAsync(request, () =>
            {
                ClearSnapshot();
                ErrorMessage = "Không thể kết nối tới Metadata Server hoặc đã xảy ra lỗi khi tải trạng thái nhân bản.";
            }).ConfigureAwait(false);
        }
        finally
        {
            var callbackExecuted = false;
            try
            {
                await RunOnUiThreadAsync(() =>
                {
                    callbackExecuted = true;
                    lock (_uiStateLock)
                    {
                        bool shouldClearLoading;
                        lock (_loadLock)
                        {
                            if (ReferenceEquals(_activeRequest, request))
                            {
                                _activeRequest = null;
                                shouldClearLoading = true;
                            }
                            else
                            {
                                shouldClearLoading = false;
                            }
                        }

                        if (shouldClearLoading)
                        {
                            try
                            {
                                IsLoading = false;
                            }
                            catch (Exception)
                            {
                                // PropertyChanged listener failed while clearing IsLoading;
                                // _activeRequest is already detached, so avoid masking the original
                                // load outcome or preventing CTS/TCS cleanup.
                            }
                        }
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception) when (!callbackExecuted)
            {
                // Dispatcher rejected or failed before executing the cleanup callback;
                // detach the request safely without touching UI-bound properties off-thread.
                DetachRequestIfCurrent(request);
            }
            finally
            {
                var shouldDisposeCts = false;
                lock (_loadLock)
                {
                    if (request.ActiveCancelCalls == 0)
                    {
                        shouldDisposeCts = true;
                    }
                    else
                    {
                        request.DisposePending = true;
                    }
                }

                if (shouldDisposeCts)
                {
                    request.Cts.Dispose();
                }

                request.Tcs.TrySetResult();
            }
        }
    }

    private Task ApplyUiUpdateIfCurrentAsync(LoadRequest request, Action update)
    {
        return RunOnUiThreadAsync(() =>
        {
            lock (_uiStateLock)
            {
                if (!IsCurrentRequest(request))
                {
                    return;
                }

                OnAfterCurrentRequestVerified?.Invoke();
                update();
            }
        });
    }

    private bool IsCurrentRequest(LoadRequest request)
    {
        lock (_loadLock)
        {
            return !_isDisposed &&
                   !request.IsCancelled &&
                   !request.Cts.IsCancellationRequested &&
                   ReferenceEquals(_activeRequest, request);
        }
    }

    private bool IsCancelledOrDisposed(LoadRequest request)
    {
        lock (_loadLock)
        {
            return _isDisposed ||
                   request.IsCancelled ||
                   request.Cts.IsCancellationRequested;
        }
    }

    private static async Task RunOnUiThreadAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(action);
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
        var requestToCancel = ExecuteUnderUiStateLock(() =>
        {
            lock (_loadLock)
            {
                return BeginCancelLocked();
            }
        });

        CompleteCancel(requestToCancel);
    }

    private void Close()
    {
        CancelPendingLoad();
        _onClose();
    }

    public void Dispose()
    {
        var requestToCancel = ExecuteUnderUiStateLock(() =>
        {
            lock (_loadLock)
            {
                if (_isDisposed) return null;
                _isDisposed = true;
                return BeginCancelLocked();
            }
        });

        CompleteCancel(requestToCancel);
    }

    private T ExecuteUnderUiStateLock<T>(Func<T> action)
    {
        var lockTaken = false;
        try
        {
            Monitor.TryEnter(_uiStateLock, 0, ref lockTaken);
            if (!lockTaken)
            {
                OnUiStateLockContended?.Invoke();
                Monitor.Enter(_uiStateLock, ref lockTaken);
            }

            return action();
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(_uiStateLock);
            }
        }
    }

    private void DetachRequestIfCurrent(LoadRequest request)
    {
        lock (_uiStateLock)
        {
            lock (_loadLock)
            {
                if (ReferenceEquals(_activeRequest, request))
                {
                    _activeRequest = null;
                }
            }
        }
    }

    private LoadRequest? BeginCancelLocked()
    {
        if (_activeRequest is null || _activeRequest.IsCancelled)
        {
            return null;
        }

        var request = _activeRequest;
        request.IsCancelled = true;
        request.ActiveCancelCalls++;
        return request;
    }

    private void CompleteCancel(LoadRequest? request)
    {
        if (request is null)
        {
            return;
        }

        try
        {
            request.Cts.Cancel();
        }
        finally
        {
            var shouldDispose = false;
            lock (_loadLock)
            {
                request.ActiveCancelCalls--;
                if (request.ActiveCancelCalls == 0 && request.DisposePending)
                {
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                request.Cts.Dispose();
            }
        }
    }

    private sealed class LoadRequest
    {
        public CancellationTokenSource Cts { get; } = new();
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsCancelled { get; set; }
        public int ActiveCancelCalls { get; set; }
        public bool DisposePending { get; set; }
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
