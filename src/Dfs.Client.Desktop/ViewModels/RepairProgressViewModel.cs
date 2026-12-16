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

public sealed class RepairProgressViewModel : ViewModelBase, IDisposable
{
    public static readonly TimeSpan DefaultAutoRefreshInterval = TimeSpan.FromSeconds(5);
    public const int DefaultStallThresholdPolls = 20;

    private readonly object _ctsLock = new();
    private readonly IDfsClient _client;
    private readonly TimeSpan _pollInterval;
    private readonly int _stallThresholdPolls;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private SessionScope? _currentSession;
    private long _sessionGeneration;
    private CancellationTokenSource? _autoRefreshCts;
    private bool _isActive;
    private volatile bool _isDisposed;
    private bool _isLoading;
    private bool _hasData;
    private bool _isAutoRefreshEnabled = true;

    private RepairOverallState _state = RepairOverallState.Healthy;
    private RepairFilterMode _filterMode = RepairFilterMode.All;
    private string _searchQuery = "";
    private string _errorMessage = "";
    private string _permissionMessage = "";
    private string _statusMessage = "Đang chờ đồng bộ dữ liệu...";
    private string _lastUpdatedText = "Chưa cập nhật";

    private int _underReplicatedChunksCount;
    private int _unavailableChunksCount;
    private int _overReplicatedChunksCount;
    private int _healthyChunksCount;
    private int _totalUniqueChunksCount;
    private int _sessionRestoredCount;
    private int _initialAffectedCount;
    private double _overallProgressPercent = 100.0;
    private int _deadDataServersCount;
    private int _aliveDataServersCount;
    private string _deadServersSummaryText = "Chưa có dữ liệu Data Server";

    private readonly List<UiRepairChunkItem> _allTrackedChunks = [];
    private readonly List<UiRepairChunkItem> _allHealthyChunks = [];

    // Wave tracking for session progress & degradation waves
    private bool _hasActiveOrCompletedWave;
    private bool _waveCompleted;
    private readonly Dictionary<string, int> _waveInitialAliveByChunkId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restoredInWaveIds = new(StringComparer.Ordinal);
    private int? _prevUnderReplicatedCount;
    private ReplicationStatusViewModel? _selectedReplicationStatusVm;
    private bool _isReplicationStatusDialogOpen;

    public ReplicationStatusViewModel? SelectedReplicationStatusVm
    {
        get => _selectedReplicationStatusVm;
        private set => SetProperty(ref _selectedReplicationStatusVm, value);
    }

    public bool IsReplicationStatusDialogOpen
    {
        get => _isReplicationStatusDialogOpen;
        private set => SetProperty(ref _isReplicationStatusDialogOpen, value);
    }
    private int? _prevRestoredCount;
    private int? _prevUnderAliveSum;
    private int _stagnantPollCount;

    public ObservableCollection<UiRepairChunkItem> FilteredChunks { get; } = [];

    // Test-only hook for deterministic concurrency/dispose race verification.
    internal Func<Task>? BeforeApplyUiStateAsync { get; set; }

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
                OnPropertyChanged(nameof(DeadServersBadgeBackground));
                OnPropertyChanged(nameof(DeadServersBadgeBorder));
                OnPropertyChanged(nameof(DeadServersBadgeForeground));
            }
        }
    }

    public bool IsAutoRefreshEnabled
    {
        get => _isAutoRefreshEnabled;
        set
        {
            if (SetProperty(ref _isAutoRefreshEnabled, value))
            {
                OnPropertyChanged(nameof(AutoRefreshStatusText));
                if (value && _isActive && !_isDisposed)
                {
                    StartAutoRefreshLoop();
                }
                else
                {
                    StopAutoRefreshLoop();
                }
            }
        }
    }

    public string AutoRefreshToggleText =>
        $"Tự động làm mới ({Math.Max(1, (int)Math.Round(_pollInterval.TotalSeconds))}s)";

    public string AutoRefreshStatusText => IsAutoRefreshEnabled
        ? $"Đang bật ({Math.Max(1, (int)Math.Round(_pollInterval.TotalSeconds))}s)"
        : "Đang tắt";

    public RepairOverallState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsHealthy));
                OnPropertyChanged(nameof(IsDegradedMonitoring));
                OnPropertyChanged(nameof(IsStalled));
                OnPropertyChanged(nameof(IsPermissionLimited));
                OnPropertyChanged(nameof(IsError));
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(HasPermissionLimitation));
                OnPropertyChanged(nameof(ShowTopStatusBanner));
                OnPropertyChanged(nameof(ShowDataContent));
                OnPropertyChanged(nameof(IsEmptyChunks));
                OnPropertyChanged(nameof(OverallStatusBadgeText));
                OnPropertyChanged(nameof(OverallStatusBannerBackground));
                OnPropertyChanged(nameof(OverallStatusBannerForeground));
                OnPropertyChanged(nameof(OverallStatusBannerBorder));
                OnPropertyChanged(nameof(ProgressBarColor));
            }
        }
    }

    public bool IsHealthy => _state == RepairOverallState.Healthy;
    public bool IsDegradedMonitoring => _state == RepairOverallState.DegradedMonitoring;
    public bool IsStalled => _state == RepairOverallState.Stalled;
    public bool IsPermissionLimited => _state == RepairOverallState.PermissionLimited;
    public bool IsError => _state == RepairOverallState.Error;
    public bool HasError => !string.IsNullOrEmpty(_errorMessage);
    public bool HasPermissionLimitation => _state == RepairOverallState.PermissionLimited && !string.IsNullOrEmpty(_permissionMessage);
    public bool ShowTopStatusBanner => !HasError && !HasPermissionLimitation;
    public bool ShowDataContent => !HasPermissionLimitation;
    public bool IsEmptyChunks => HasData && !IsLoading && !HasError && !HasPermissionLimitation && FilteredChunks.Count == 0;

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ShowTopStatusBanner));
                OnPropertyChanged(nameof(IsEmptyChunks));
            }
        }
    }

    public string PermissionMessage
    {
        get => _permissionMessage;
        private set
        {
            if (SetProperty(ref _permissionMessage, value))
            {
                OnPropertyChanged(nameof(HasPermissionLimitation));
                OnPropertyChanged(nameof(ShowTopStatusBanner));
                OnPropertyChanged(nameof(ShowDataContent));
                OnPropertyChanged(nameof(IsEmptyChunks));
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string LastUpdatedText
    {
        get => _lastUpdatedText;
        private set => SetProperty(ref _lastUpdatedText, value);
    }

    public int UnderReplicatedChunksCount
    {
        get => _underReplicatedChunksCount;
        private set
        {
            if (SetProperty(ref _underReplicatedChunksCount, value))
            {
                OnPropertyChanged(nameof(UnderReplicatedFilterText));
            }
        }
    }

    public int UnavailableChunksCount
    {
        get => _unavailableChunksCount;
        private set
        {
            if (SetProperty(ref _unavailableChunksCount, value))
            {
                OnPropertyChanged(nameof(UnavailableFilterText));
                OnPropertyChanged(nameof(OverallProgressText));
            }
        }
    }

    public int OverReplicatedChunksCount
    {
        get => _overReplicatedChunksCount;
        private set
        {
            if (SetProperty(ref _overReplicatedChunksCount, value))
            {
                OnPropertyChanged(nameof(OverReplicatedFilterText));
            }
        }
    }

    public int HealthyChunksCount
    {
        get => _healthyChunksCount;
        private set
        {
            if (SetProperty(ref _healthyChunksCount, value))
            {
                OnPropertyChanged(nameof(HealthyFilterText));
            }
        }
    }

    public int TotalUniqueChunksCount
    {
        get => _totalUniqueChunksCount;
        private set => SetProperty(ref _totalUniqueChunksCount, value);
    }

    public int SessionRestoredCount
    {
        get => _sessionRestoredCount;
        private set
        {
            if (SetProperty(ref _sessionRestoredCount, value))
            {
                OnPropertyChanged(nameof(RestoredFilterText));
                OnPropertyChanged(nameof(OverallProgressText));
            }
        }
    }

    public int InitialAffectedCount
    {
        get => _initialAffectedCount;
        private set
        {
            if (SetProperty(ref _initialAffectedCount, value))
            {
                OnPropertyChanged(nameof(OverallProgressText));
            }
        }
    }

    public double OverallProgressPercent
    {
        get => _overallProgressPercent;
        private set
        {
            if (SetProperty(ref _overallProgressPercent, value))
            {
                OnPropertyChanged(nameof(OverallProgressText));
                OnPropertyChanged(nameof(ProgressBarColor));
            }
        }
    }

    public string OverallProgressText => _initialAffectedCount > 0
        ? (_unavailableChunksCount > 0
            ? $"{_overallProgressPercent:F0}% ({_sessionRestoredCount} / {_initialAffectedCount} đã phục hồi · còn {_unavailableChunksCount} chunk không khả dụng)"
            : $"{_overallProgressPercent:F0}% ({_sessionRestoredCount} / {_initialAffectedCount} chunk đã phục hồi)")
        : (_unavailableChunksCount > 0
            ? $"{_overallProgressPercent:F0}% (Còn {_unavailableChunksCount} chunk không khả dụng)"
            : (HasData ? "100% (Không có chunk thiếu bản sao)" : $"{_overallProgressPercent:F0}%"));

    public int DeadDataServersCount
    {
        get => _deadDataServersCount;
        private set
        {
            if (SetProperty(ref _deadDataServersCount, value))
            {
                OnPropertyChanged(nameof(HasDeadDataServers));
                OnPropertyChanged(nameof(DeadServersBadgeBackground));
                OnPropertyChanged(nameof(DeadServersBadgeBorder));
                OnPropertyChanged(nameof(DeadServersBadgeForeground));
            }
        }
    }

    public bool HasDeadDataServers => _deadDataServersCount > 0;

    public string DeadServersBadgeBackground => !HasData
        ? "#F1F5F9"
        : HasDeadDataServers ? "#FEF2F2" : "#ECFDF5";

    public string DeadServersBadgeBorder => !HasData
        ? "#CBD5E1"
        : HasDeadDataServers ? "#FCA5A5" : "#86EFAC";

    public string DeadServersBadgeForeground => !HasData
        ? "#475569"
        : HasDeadDataServers ? "#991B1B" : "#166534";

    public int AliveDataServersCount
    {
        get => _aliveDataServersCount;
        private set => SetProperty(ref _aliveDataServersCount, value);
    }

    public string DeadServersSummaryText
    {
        get => _deadServersSummaryText;
        private set => SetProperty(ref _deadServersSummaryText, value);
    }

    public string OverallStatusBadgeText => _state switch
    {
        RepairOverallState.Healthy => "HỆ THỐNG KHỎE MẠNH",
        RepairOverallState.DegradedMonitoring => "ĐANG THEO DÕI PHỤC HỒI",
        RepairOverallState.Stalled => "CẢNH BÁO: TẠM DỪNG / THIẾU ĐÍCH",
        RepairOverallState.PermissionLimited => "GIỚI HẠN QUYỀN TRUY CẬP",
        RepairOverallState.Error => "LỖI ĐỒNG BỘ DỮ LIỆU",
        _ => "KHÔNG XÁC ĐỊNH"
    };

    public string OverallStatusBannerBackground => _state switch
    {
        RepairOverallState.Healthy => "#ECFDF5",
        RepairOverallState.DegradedMonitoring => "#EFF6FF",
        RepairOverallState.Stalled => "#FFFBEB",
        RepairOverallState.PermissionLimited => "#FEF3C7",
        RepairOverallState.Error => "#FEF2F2",
        _ => "#F8FAFC"
    };

    public string OverallStatusBannerForeground => _state switch
    {
        RepairOverallState.Healthy => "#166534",
        RepairOverallState.DegradedMonitoring => "#1D4ED8",
        RepairOverallState.Stalled => "#92400E",
        RepairOverallState.PermissionLimited => "#92400E",
        RepairOverallState.Error => "#991B1B",
        _ => "#334155"
    };

    public string OverallStatusBannerBorder => _state switch
    {
        RepairOverallState.Healthy => "#86EFAC",
        RepairOverallState.DegradedMonitoring => "#93C5FD",
        RepairOverallState.Stalled => "#FCD34D",
        RepairOverallState.PermissionLimited => "#FCD34D",
        RepairOverallState.Error => "#FCA5A5",
        _ => "#CBD5E1"
    };

    public string ProgressBarColor => _state switch
    {
        RepairOverallState.Healthy => "#16A34A",
        RepairOverallState.Stalled => "#D97706",
        RepairOverallState.Error => "#DC2626",
        RepairOverallState.PermissionLimited => "#D97706",
        _ => _unavailableChunksCount > 0 ? "#DC2626" : "#0284C7"
    };

    public RepairFilterMode FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                OnPropertyChanged(nameof(IsAllFilter));
                OnPropertyChanged(nameof(IsUnderReplicatedFilter));
                OnPropertyChanged(nameof(IsUnavailableFilter));
                OnPropertyChanged(nameof(IsOverReplicatedFilter));
                OnPropertyChanged(nameof(IsRestoredFilter));
                OnPropertyChanged(nameof(IsHealthyFilter));
                OnPropertyChanged(nameof(IsEverythingFilter));
                ApplyFilter();
            }
        }
    }

    public bool IsAllFilter => _filterMode == RepairFilterMode.All;
    public bool IsUnderReplicatedFilter => _filterMode == RepairFilterMode.UnderReplicated;
    public bool IsUnavailableFilter => _filterMode == RepairFilterMode.Unavailable;
    public bool IsOverReplicatedFilter => _filterMode == RepairFilterMode.OverReplicated;
    public bool IsRestoredFilter => _filterMode == RepairFilterMode.Restored;
    public bool IsHealthyFilter => _filterMode == RepairFilterMode.Healthy;
    public bool IsEverythingFilter => _filterMode == RepairFilterMode.Everything;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? ""))
            {
                OnPropertyChanged(nameof(HasSearchQuery));
                ApplyFilter();
            }
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(_searchQuery);

    public string EverythingFilterText => $"Tất cả bản sao ({_totalUniqueChunksCount})";
    public string AllFilterText => $"Cần chú ý ({_allTrackedChunks.Count})";
    public string UnderReplicatedFilterText => $"Thiếu bản sao ({_underReplicatedChunksCount})";
    public string UnavailableFilterText => $"Không khả dụng ({_unavailableChunksCount})";
    public string OverReplicatedFilterText => $"Bản thừa ({_overReplicatedChunksCount})";
    public string RestoredFilterText => $"Đã phục hồi ({_sessionRestoredCount})";
    public string HealthyFilterText => $"Đủ bản sao ({_healthyChunksCount})";

    public AsyncRelayCommand RefreshCommand { get; }
    public ICommand FilterEverythingCommand { get; }
    public ICommand FilterAllCommand { get; }
    public ICommand FilterUnderReplicatedCommand { get; }
    public ICommand FilterUnavailableCommand { get; }
    public ICommand FilterOverReplicatedCommand { get; }
    public ICommand FilterRestoredCommand { get; }
    public ICommand FilterHealthyCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand OpenChunkReplicationDetailsCommand { get; }
    public ICommand CloseReplicationDetailsCommand { get; }

    public RepairProgressViewModel(
        IDfsClient client,
        TimeSpan? pollInterval = null,
        int stallThresholdPolls = DefaultStallThresholdPolls,
        RepairFilterMode initialFilterMode = RepairFilterMode.All)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        if (pollInterval is { } interval && interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        if (stallThresholdPolls < 1)
            throw new ArgumentOutOfRangeException(nameof(stallThresholdPolls));

        _pollInterval = pollInterval ?? DefaultAutoRefreshInterval;
        _stallThresholdPolls = stallThresholdPolls;
        _filterMode = initialFilterMode;

        RefreshCommand = new AsyncRelayCommand(RefreshWithActiveSessionAsync, () => !IsLoading);
        FilterEverythingCommand = new RelayCommand(() => FilterMode = RepairFilterMode.Everything);
        FilterAllCommand = new RelayCommand(() => FilterMode = RepairFilterMode.All);
        FilterUnderReplicatedCommand = new RelayCommand(() => FilterMode = RepairFilterMode.UnderReplicated);
        FilterUnavailableCommand = new RelayCommand(() => FilterMode = RepairFilterMode.Unavailable);
        FilterOverReplicatedCommand = new RelayCommand(() => FilterMode = RepairFilterMode.OverReplicated);
        FilterRestoredCommand = new RelayCommand(() => FilterMode = RepairFilterMode.Restored);
        FilterHealthyCommand = new RelayCommand(() => FilterMode = RepairFilterMode.Healthy);
        ClearSearchCommand = new RelayCommand(() => SearchQuery = "");
        DismissErrorCommand = new RelayCommand(() => ErrorMessage = "");
        OpenChunkReplicationDetailsCommand = new RelayCommand(param =>
        {
            if (param is not UiRepairChunkItem item || string.IsNullOrWhiteSpace(item.PrimaryFileId))
                return;

            var prev = SelectedReplicationStatusVm;
            SelectedReplicationStatusVm = new ReplicationStatusViewModel(
                _client,
                item.PrimaryFileId,
                item.FilePath,
                item.PrimaryFileName ?? System.IO.Path.GetFileName(item.FilePath),
                onClose: CloseReplicationDetails,
                version: item.PrimaryVersion);
            prev?.Dispose();
            IsReplicationStatusDialogOpen = true;
            _ = SelectedReplicationStatusVm.LoadAsync();
        });
        CloseReplicationDetailsCommand = new RelayCommand(CloseReplicationDetails);
    }

    private void CloseReplicationDetails()
    {
        IsReplicationStatusDialogOpen = false;
        var current = SelectedReplicationStatusVm;
        SelectedReplicationStatusVm = null;
        current?.Dispose();
    }

    public async Task ActivateAsync()
    {
        if (_isDisposed) return;

        _isActive = true;
        var scope = ResetSessionScope();
        try
        {
            await LoadRepairProgressCoreAsync(waitIfBusy: true, scope.Cts.Token, scope.Generation);

            if (_isActive && _isAutoRefreshEnabled && !_isDisposed && !scope.Cts.IsCancellationRequested)
            {
                StartAutoRefreshLoop();
            }
        }
        finally
        {
            ReleaseSessionScope(scope);
        }
    }

    public void Deactivate()
    {
        _isActive = false;
        CancelCurrentSession();
        StopAutoRefreshLoop();
    }

    public Task LoadRepairProgressAsync(CancellationToken cancellationToken = default)
        => LoadRepairProgressCoreAsync(waitIfBusy: true, cancellationToken, Volatile.Read(ref _sessionGeneration));

    private async Task RefreshWithActiveSessionAsync()
    {
        var scope = AcquireActiveSession();
        if (scope is not null)
        {
            try
            {
                await LoadRepairProgressCoreAsync(waitIfBusy: true, scope.Cts.Token, scope.Generation);
            }
            finally
            {
                ReleaseSessionScope(scope);
            }
        }
        else if (!_isDisposed)
        {
            await LoadRepairProgressCoreAsync(waitIfBusy: true, CancellationToken.None, Volatile.Read(ref _sessionGeneration));
        }
    }

    private async Task LoadRepairProgressCoreAsync(bool waitIfBusy, CancellationToken cancellationToken, long sessionGeneration)
    {
        if (_isDisposed) return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var effectiveToken = linkedCts.Token;
        if (effectiveToken.IsCancellationRequested) return;

        var acquired = false;
        try
        {
            if (waitIfBusy)
            {
                await _loadGate.WaitAsync(effectiveToken);
                acquired = true;
            }
            else
            {
                acquired = await _loadGate.WaitAsync(0, effectiveToken);
                if (!acquired) return;
            }

            if (IsStaleOrCancelled(sessionGeneration, effectiveToken)) return;

            await RunOnUiThreadAsync(() =>
            {
                if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
                {
                    IsLoading = true;
                }
            });

            var rawSnapshot = await CollectClusterReplicationAsync(effectiveToken);

            if (BeforeApplyUiStateAsync is not null)
            {
                await BeforeApplyUiStateAsync();
            }

            if (IsStaleOrCancelled(sessionGeneration, effectiveToken)) return;

            await RunOnUiThreadAsync(() =>
            {
                if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
                {
                    ApplySnapshot(rawSnapshot);
                }
            });
        }
        catch (OperationCanceledException) when (IsStaleOrCancelled(sessionGeneration, effectiveToken))
        {
            // Expected on Deactivate(), Dispose(), or caller cancellation.
        }
        catch (OperationCanceledException)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await ApplyErrorOnUiAsync(
                    sessionGeneration,
                    effectiveToken,
                    "Yêu cầu kiểm tra tiến độ phục hồi đã quá thời gian chờ (Timeout).");
            }
        }
        catch (TimeoutException)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await ApplyErrorOnUiAsync(
                    sessionGeneration,
                    effectiveToken,
                    "Kết nối tới Metadata Server quá thời gian chờ (Timeout).");
            }
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Forbidden)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
                    {
                        ApplyPermissionLimited(
                            "Tài khoản hiện tại không đủ quyền để quét toàn bộ thư mục/tệp tin (yêu cầu quyền Admin: item.list và file.read). " +
                            "Vui lòng đăng nhập bằng tài khoản Admin hoặc kiểm tra trạng thái cụm tại màn hình Cluster Status.");
                    }
                });
            }
        }
        catch (DfsException ex)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await ApplyErrorOnUiAsync(sessionGeneration, effectiveToken, MapDfsError(ex));
            }
        }
        catch (Exception ex)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await ApplyErrorOnUiAsync(
                    sessionGeneration,
                    effectiveToken,
                    $"Lỗi kết nối khi đồng bộ tiến độ phục hồi: {ex.Message}");
            }
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (!_isDisposed && sessionGeneration == Volatile.Read(ref _sessionGeneration))
                        {
                            IsLoading = false;
                        }
                    });
                }
                finally
                {
                    _loadGate.Release();
                }
            }
        }
    }

    private async Task ApplyErrorOnUiAsync(long sessionGeneration, CancellationToken effectiveToken, string message)
    {
        if (BeforeApplyUiStateAsync is not null)
        {
            await BeforeApplyUiStateAsync();
        }

        await RunOnUiThreadAsync(() =>
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                ErrorMessage = message;
                PermissionMessage = "";
                StatusMessage = "Không thể đồng bộ trạng thái phục hồi.";
                State = RepairOverallState.Error;
            }
        });
    }

    private async Task<CollectedClusterSnapshot> CollectClusterReplicationAsync(CancellationToken cancellationToken)
    {
        var cluster = await _client.ClusterStatusDetailsAsync(cancellationToken).ConfigureAwait(false);
        var dataServers = cluster.DataServers ?? [];
        var deadServerIds = dataServers
            .Where(s => s.Status == DataServerStatus.Dead)
            .Select(s => s.NodeId)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var aliveServersCount = dataServers.Count(s => s.Status == DataServerStatus.Alive);

        var chunksById = new Dictionary<string, AggregatedChunkState>(StringComparer.Ordinal);
        int? replicationFactor = null;

        try
        {
            var clusterRep = await _client.GetReplicationStatusAsync("*", 0, cancellationToken).ConfigureAwait(false);
            if (clusterRep is not null && clusterRep.Item.Kind == ItemKind.Folder && clusterRep.Item.Path == "/")
            {
                replicationFactor = clusterRep.ReplicationFactor;
                foreach (var chunk in clusterRep.Chunks)
                {
                    if (!chunksById.TryGetValue(chunk.ChunkId, out var agg))
                    {
                        agg = new AggregatedChunkState(chunk);
                        chunksById[chunk.ChunkId] = agg;
                    }
                    else
                    {
                        agg.UpdateLatest(chunk);
                    }

                    var filePath = string.IsNullOrWhiteSpace(chunk.FilePath) ? "/" : chunk.FilePath;
                    var fileId = string.IsNullOrWhiteSpace(chunk.FileId) ? filePath : chunk.FileId;
                    var fileName = filePath == "/" ? "/" : filePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? filePath;
                    agg.AddReference(fileId, filePath, fileName, chunk.FileVersion > 0 ? chunk.FileVersion : 1);
                }

                return new CollectedClusterSnapshot(
                    dataServers.Count,
                    aliveServersCount,
                    deadServerIds,
                    replicationFactor,
                    chunksById);
            }
        }
        catch (DfsException ex) when (ex.Code is ErrorCode.NotFound or ErrorCode.BadRequest)
        {
            // Older server without cluster-wide '*' support: fall back to BFS traversal.
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DfsException)
        {
            // Unit-test mock without '*' entry: fall back to BFS traversal.
        }

        var visitedFolders = new HashSet<string>(StringComparer.Ordinal);
        var folderQueue = new Queue<string>();
        folderQueue.Enqueue("/");

        var discoveredFiles = new Dictionary<string, ItemInfo>(StringComparer.Ordinal);

        while (folderQueue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folderPath = folderQueue.Dequeue();
            if (!visitedFolders.Add(folderPath))
                continue;

            IReadOnlyList<ItemInfo> children;
            try
            {
                children = await _client.ListDirAsync(folderPath, cancellationToken).ConfigureAwait(false);
            }
            catch (DfsException ex) when (ex.Code == ErrorCode.NotFound || (ex.Code == ErrorCode.Forbidden && folderPath != "/"))
            {
                continue;
            }

            foreach (var item in children)
            {
                if (item.Kind == ItemKind.Folder)
                {
                    if (!visitedFolders.Contains(item.Path))
                    {
                        folderQueue.Enqueue(item.Path);
                    }
                }
                else if (item.Kind == ItemKind.File)
                {
                    discoveredFiles.TryAdd(item.Id, item);
                }
            }
        }

        foreach (var file in discoveredFiles.Values.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<VersionInfo> versions;
            try
            {
                versions = await _client.ListVersionsAsync(file.Path, cancellationToken).ConfigureAwait(false);
            }
            catch (DfsException ex) when (ex.Code == ErrorCode.NotFound)
            {
                continue;
            }

            var versionNumbers = versions.Count > 0
                ? versions.Select(v => v.Version).Distinct().OrderByDescending(v => v).ToList()
                : (file.CurrentVersion > 0 ? [file.CurrentVersion] : []);

            foreach (var versionNumber in versionNumbers)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ReplicationStatusResponse rep;
                try
                {
                    rep = await _client.GetReplicationStatusAsync(file.Id, versionNumber, cancellationToken).ConfigureAwait(false);
                }
                catch (DfsException ex) when (ex.Code == ErrorCode.NotFound)
                {
                    continue;
                }

                replicationFactor ??= rep.ReplicationFactor;

                foreach (var chunk in rep.Chunks)
                {
                    if (!chunksById.TryGetValue(chunk.ChunkId, out var agg))
                    {
                        agg = new AggregatedChunkState(chunk);
                        chunksById[chunk.ChunkId] = agg;
                    }
                    else
                    {
                        agg.UpdateLatest(chunk);
                    }

                    agg.AddReference(file.Id, file.Path, file.Name, rep.Version);
                }
            }
        }

        return new CollectedClusterSnapshot(
            dataServers.Count,
            aliveServersCount,
            deadServerIds,
            replicationFactor,
            chunksById);
    }

    private void ApplySnapshot(CollectedClusterSnapshot snapshot)
    {
        var chunksById = snapshot.ChunksById;

        var underReplicatedIds = chunksById.Values
            .Where(c => c.Latest.Status == ReplicationHealth.UnderReplicated)
            .Select(c => c.Latest.ChunkId)
            .ToHashSet(StringComparer.Ordinal);

        var unavailableCount = chunksById.Values.Count(c => c.Latest.Status == ReplicationHealth.Unavailable);
        var overReplicatedCount = chunksById.Values.Count(c => c.Latest.Status == ReplicationHealth.OverReplicated);
        var healthyCount = chunksById.Values.Count(c => c.Latest.Status == ReplicationHealth.Healthy);

        // Start a fresh wave when UnderReplicated chunks appear for the first time
        // or after a previous degradation wave finished (UnderReplicated dropped to 0).
        if (underReplicatedIds.Count > 0 && (_waveCompleted || !_hasActiveOrCompletedWave))
        {
            _hasActiveOrCompletedWave = true;
            _waveCompleted = false;
            _waveInitialAliveByChunkId.Clear();
            _restoredInWaveIds.Clear();
            _stagnantPollCount = 0;
            _prevUnderReplicatedCount = null;
            _prevRestoredCount = null;
            _prevUnderAliveSum = null;
        }

        if (_hasActiveOrCompletedWave)
        {
            // Prune chunks that disappeared from the namespace (deleted files/versions):
            // never count them as restored, and remove them from the baseline so progress does not stay stuck below 100%.
            var missingIds = _waveInitialAliveByChunkId.Keys
                .Where(id => !chunksById.ContainsKey(id))
                .ToList();
            foreach (var missingId in missingIds)
            {
                _waveInitialAliveByChunkId.Remove(missingId);
                _restoredInWaveIds.Remove(missingId);
            }

            if (!_waveCompleted)
            {
                foreach (var chunk in chunksById.Values)
                {
                    if (chunk.Latest.Status == ReplicationHealth.UnderReplicated)
                    {
                        _waveInitialAliveByChunkId.TryAdd(chunk.Latest.ChunkId, chunk.Latest.AliveReplicas);
                        _restoredInWaveIds.Remove(chunk.Latest.ChunkId);
                    }
                }
            }

            foreach (var trackedId in _waveInitialAliveByChunkId.Keys)
            {
                if (!chunksById.TryGetValue(trackedId, out var current))
                {
                    continue;
                }

                // Only count as restored when healthy/over-replicated; NEVER count Unavailable chunks.
                if (current.Latest.Status is ReplicationHealth.Healthy or ReplicationHealth.OverReplicated)
                {
                    _restoredInWaveIds.Add(trackedId);
                }
                else if (current.Latest.Status == ReplicationHealth.Unavailable)
                {
                    _restoredInWaveIds.Remove(trackedId);
                }
            }

            if (!_waveCompleted && underReplicatedIds.Count == 0)
            {
                _waveCompleted = true;
                _stagnantPollCount = 0;
            }
        }

        if (underReplicatedIds.Count > 0)
        {
            var currentUnderAliveSum = chunksById.Values
                .Where(c => c.Latest.Status == ReplicationHealth.UnderReplicated)
                .Sum(c => c.Latest.AliveReplicas);

            var madeProgress = (_prevUnderReplicatedCount.HasValue && underReplicatedIds.Count < _prevUnderReplicatedCount.Value)
                               || (_prevRestoredCount.HasValue && _restoredInWaveIds.Count > _prevRestoredCount.Value)
                               || (_prevUnderAliveSum.HasValue && underReplicatedIds.Count == _prevUnderReplicatedCount && currentUnderAliveSum > _prevUnderAliveSum.Value);
            if (_prevUnderReplicatedCount is null || madeProgress)
            {
                _stagnantPollCount = 0;
            }
            else
            {
                _stagnantPollCount++;
            }

            _prevUnderReplicatedCount = underReplicatedIds.Count;
            _prevRestoredCount = _restoredInWaveIds.Count;
            _prevUnderAliveSum = currentUnderAliveSum;
        }
        else
        {
            _stagnantPollCount = 0;
            _prevUnderReplicatedCount = null;
            _prevRestoredCount = null;
            _prevUnderAliveSum = null;
        }

        var initialAffected = _waveInitialAliveByChunkId.Count;
        var sessionRestored = _restoredInWaveIds.Count;
        var untrackedUnavailableCount = chunksById.Values.Count(
            c => c.Latest.Status == ReplicationHealth.Unavailable && !_waveInitialAliveByChunkId.ContainsKey(c.Latest.ChunkId));
        var effectiveTotal = initialAffected + untrackedUnavailableCount;

        var progressPercent = effectiveTotal > 0
            ? Math.Clamp(sessionRestored * 100.0 / effectiveTotal, 0.0, unavailableCount > 0 ? 99.0 : 100.0)
            : (underReplicatedIds.Count == 0 && unavailableCount == 0 ? 100.0 : 0.0);

        RepairOverallState nextState;
        string statusMessage;

        if (underReplicatedIds.Count == 0 && unavailableCount == 0)
        {
            nextState = RepairOverallState.Healthy;
            statusMessage = snapshot.DeadServerIds.Count > 0
                ? $"Không còn chunk thiếu bản sao (đã phục hồi đủ bản sao dù {string.Join(", ", snapshot.DeadServerIds)} đang DEAD)."
                : "Tất cả chunk đều đạt số bản sao mục tiêu.";
        }
        else if (underReplicatedIds.Count > 0)
        {
            if (_stagnantPollCount >= _stallThresholdPolls)
            {
                nextState = RepairOverallState.Stalled;
                statusMessage =
                    $"Cảnh báo (suy luận phía client): Còn {underReplicatedIds.Count} chunk thiếu bản sao chưa ghi nhận thay đổi sau {_stagnantPollCount} chu kỳ làm mới liên tiếp " +
                    "(có thể đang sao chép chunk lớn, chờ chu kỳ quét hoặc thiếu node đích phù hợp).";
            }
            else
            {
                nextState = RepairOverallState.DegradedMonitoring;
                statusMessage = snapshot.DeadServerIds.Count > 0
                    ? $"Đang theo dõi phục hồi {underReplicatedIds.Count} chunk thiếu bản sao (Nguồn sự cố: {string.Join(", ", snapshot.DeadServerIds)} DEAD)."
                    : $"Đang theo dõi phục hồi {underReplicatedIds.Count} chunk thiếu bản sao.";
            }
        }
        else
        {
            nextState = RepairOverallState.DegradedMonitoring;
            statusMessage =
                $"Không còn chunk thiếu bản sao có nguồn sao chép (UnderReplicated = 0), nhưng còn {unavailableCount} chunk không khả dụng (0 bản sao ALIVE).";
        }

        _allTrackedChunks.Clear();
        _allHealthyChunks.Clear();
        foreach (var agg in chunksById.Values)
        {
            var isRestored = _restoredInWaveIds.Contains(agg.Latest.ChunkId);

            var aliveNodeIds = agg.Latest.Replicas
                .Where(r => r.ServerRegistered && r.Status == DataServerStatus.Alive)
                .Select(r => r.NodeId)
                .ToList();
            var deadNodeIds = agg.Latest.Replicas
                .Where(r => !r.ServerRegistered || r.Status != DataServerStatus.Alive)
                .Select(r => r.ServerRegistered ? r.NodeId : $"{r.NodeId} (unregistered)")
                .ToList();

            var initialAlive = _waveInitialAliveByChunkId.TryGetValue(agg.Latest.ChunkId, out var init)
                ? init
                : agg.Latest.AliveReplicas;

            var item = new UiRepairChunkItem(
                agg.Latest.ChunkId,
                agg.GetFilePathSummary(),
                agg.GetVersionSummary(),
                agg.Latest.Size,
                agg.Latest.TargetReplicas,
                agg.Latest.AliveReplicas,
                initialAlive,
                agg.Latest.Status,
                isRestored,
                aliveNodeIds,
                deadNodeIds,
                agg.PrimaryFileId,
                agg.PrimaryVersion,
                agg.PrimaryFileName);

            if (agg.Latest.Status == ReplicationHealth.Healthy)
            {
                _allHealthyChunks.Add(item);
                if (!isRestored)
                {
                    continue;
                }
            }

            _allTrackedChunks.Add(item);
        }

        _allTrackedChunks.Sort(CompareChunkItems);
        _allHealthyChunks.Sort(CompareChunkItems);

        HasData = true;
        ErrorMessage = "";
        PermissionMessage = "";

        TotalUniqueChunksCount = chunksById.Count;
        HealthyChunksCount = healthyCount;
        UnderReplicatedChunksCount = underReplicatedIds.Count;
        UnavailableChunksCount = unavailableCount;
        OverReplicatedChunksCount = overReplicatedCount;
        InitialAffectedCount = initialAffected;
        SessionRestoredCount = sessionRestored;
        OverallProgressPercent = progressPercent;

        AliveDataServersCount = snapshot.AliveServersCount;
        DeadDataServersCount = snapshot.DeadServerIds.Count;
        DeadServersSummaryText = snapshot.DeadServerIds.Count > 0
            ? $"Data Server DEAD: {string.Join(", ", snapshot.DeadServerIds)} ({snapshot.AliveServersCount}/{snapshot.TotalServersCount} ALIVE)"
            : $"Tất cả Data Server đang ALIVE ({snapshot.AliveServersCount}/{snapshot.TotalServersCount})";

        StatusMessage = statusMessage;
        State = nextState;
        LastUpdatedText = $"Cập nhật lúc {DateTime.Now:HH:mm:ss}";

        OnPropertyChanged(nameof(EverythingFilterText));
        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(OverallProgressText));
        ApplyFilter();
    }

    private void ApplyPermissionLimited(string message)
    {
        _allTrackedChunks.Clear();
        _allHealthyChunks.Clear();
        FilteredChunks.Clear();
        _hasActiveOrCompletedWave = false;
        _waveCompleted = false;
        _waveInitialAliveByChunkId.Clear();
        _restoredInWaveIds.Clear();
        _prevUnderReplicatedCount = null;
        _prevRestoredCount = null;
        _prevUnderAliveSum = null;
        _stagnantPollCount = 0;

        HasData = false;
        TotalUniqueChunksCount = 0;
        HealthyChunksCount = 0;
        UnderReplicatedChunksCount = 0;
        UnavailableChunksCount = 0;
        OverReplicatedChunksCount = 0;
        InitialAffectedCount = 0;
        SessionRestoredCount = 0;
        OverallProgressPercent = 0.0;
        AliveDataServersCount = 0;
        DeadDataServersCount = 0;
        DeadServersSummaryText = "Không đủ quyền truy cập dữ liệu nhân bản toàn cụm";

        ErrorMessage = "";
        PermissionMessage = message;
        StatusMessage = "Giới hạn quyền truy cập.";
        State = RepairOverallState.PermissionLimited;
        LastUpdatedText = $"Cập nhật lúc {DateTime.Now:HH:mm:ss}";
        OnPropertyChanged(nameof(EverythingFilterText));
        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(OverallProgressText));
        OnPropertyChanged(nameof(IsEmptyChunks));
    }

    private void ApplyFilter()
    {
        FilteredChunks.Clear();
        IEnumerable<UiRepairChunkItem> items = _filterMode switch
        {
            RepairFilterMode.Everything => _allTrackedChunks.Concat(
                _allHealthyChunks.Where(h => !h.IsRestoredInSession)),
            RepairFilterMode.UnderReplicated => _allTrackedChunks.Where(c => c.Health == ReplicationHealth.UnderReplicated),
            RepairFilterMode.Unavailable => _allTrackedChunks.Where(c => c.Health == ReplicationHealth.Unavailable),
            RepairFilterMode.OverReplicated => _allTrackedChunks.Where(c => c.Health == ReplicationHealth.OverReplicated),
            RepairFilterMode.Restored => _allTrackedChunks.Where(c => c.IsRestoredInSession),
            RepairFilterMode.Healthy => _allHealthyChunks,
            _ => _allTrackedChunks
        };

        var query = _searchQuery.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(c =>
                c.ChunkId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.FilePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.AliveReplicaNodeIds.Any(id => id.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                c.DeadOrUnregisteredNodeIds.Any(id => id.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var item in items)
        {
            FilteredChunks.Add(item);
        }

        OnPropertyChanged(nameof(IsEmptyChunks));
    }

    private static int CompareChunkItems(UiRepairChunkItem a, UiRepairChunkItem b)
    {
        var rankA = GetHealthSortRank(a);
        var rankB = GetHealthSortRank(b);
        if (rankA != rankB) return rankA.CompareTo(rankB);
        var aliveCmp = a.AliveReplicas.CompareTo(b.AliveReplicas);
        return aliveCmp != 0 ? aliveCmp : string.Compare(a.ChunkId, b.ChunkId, StringComparison.Ordinal);
    }

    private static int GetHealthSortRank(UiRepairChunkItem item) => item.IsRestoredInSession
        ? 3
        : item.Health switch
        {
            ReplicationHealth.Unavailable => 0,
            ReplicationHealth.UnderReplicated => 1,
            ReplicationHealth.OverReplicated => 2,
            _ => 4
        };

    private static string MapDfsError(DfsException ex) => ex.Code switch
    {
        ErrorCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
        ErrorCode.Forbidden => "Bạn không có quyền truy cập dữ liệu phục hồi (yêu cầu quyền Admin).",
        ErrorCode.NotLeader => "Không tìm thấy Metadata Leader hiện tại. Vui lòng thử lại sau.",
        ErrorCode.Unavailable => "Không thể kết nối tới Metadata Server.",
        _ => $"Không thể tải tiến độ phục hồi ({ex.Code}): {ex.Message}"
    };

    private bool IsStaleOrCancelled(long sessionGeneration, CancellationToken effectiveToken)
        => _isDisposed
           || effectiveToken.IsCancellationRequested
           || sessionGeneration != Volatile.Read(ref _sessionGeneration);

    private SessionScope ResetSessionScope()
    {
        lock (_ctsLock)
        {
            var gen = Interlocked.Increment(ref _sessionGeneration);
            var next = new SessionScope(gen) { RefCount = 2 };
            var prev = _currentSession;
            _currentSession = next;
            if (prev is not null)
            {
                prev.Cancelled = true;
                prev.Cts.Cancel();
                if (--prev.RefCount == 0)
                {
                    prev.Cts.Dispose();
                }
            }

            return next;
        }
    }

    private SessionScope? AcquireActiveSession()
    {
        lock (_ctsLock)
        {
            if (_isDisposed || _currentSession is null || _currentSession.Cancelled)
                return null;

            _currentSession.RefCount++;
            return _currentSession;
        }
    }

    private void ReleaseSessionScope(SessionScope? scope)
    {
        if (scope is null) return;

        lock (_ctsLock)
        {
            if (--scope.RefCount == 0)
            {
                scope.Cts.Dispose();
            }
        }
    }

    private void CancelCurrentSession()
    {
        lock (_ctsLock)
        {
            Interlocked.Increment(ref _sessionGeneration);
            var prev = _currentSession;
            _currentSession = null;
            if (prev is not null)
            {
                prev.Cancelled = true;
                prev.Cts.Cancel();
                if (--prev.RefCount == 0)
                {
                    prev.Cts.Dispose();
                }
            }
        }
    }

    private void StartAutoRefreshLoop()
    {
        StopAutoRefreshLoop();

        var cts = new CancellationTokenSource();
        _autoRefreshCts = cts;
        _ = RunAutoRefreshLoopAsync(cts);
    }

    private void StopAutoRefreshLoop()
    {
        var cts = Interlocked.Exchange(ref _autoRefreshCts, null);
        cts?.Cancel();
    }

    private async Task RunAutoRefreshLoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                // Wait after the previous cycle completes rather than using a fixed-rate timer,
                // so slow crawls never queue back-to-back refreshes with zero rest gap.
                await Task.Delay(_pollInterval, token);

                if (!_isActive || !_isAutoRefreshEnabled || _isDisposed)
                    break;

                var scope = AcquireActiveSession();
                if (scope is null)
                    break;

                try
                {
                    using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Cts.Token);
                    await LoadRepairProgressCoreAsync(waitIfBusy: false, tickCts.Token, scope.Generation);
                }
                finally
                {
                    ReleaseSessionScope(scope);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Deactivate() or Dispose().
        }
        finally
        {
            cts.Dispose();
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

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _isActive = false;
        CancelCurrentSession();
        StopAutoRefreshLoop();
        CloseReplicationDetails();
        _disposeCts.Cancel();
    }

    private sealed class SessionScope(long generation)
    {
        public CancellationTokenSource Cts { get; } = new();
        public long Generation { get; } = generation;
        public int RefCount { get; set; } = 1;
        public bool Cancelled { get; set; }
    }

    private sealed class AggregatedChunkState(ChunkReplicationStatus initial)
    {
        private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
        private readonly SortedSet<int> _versions = [];

        public ChunkReplicationStatus Latest { get; private set; } = initial;
        public string? PrimaryFileId { get; private set; }
        public string? PrimaryFileName { get; private set; }
        public int PrimaryVersion { get; private set; }

        public void UpdateLatest(ChunkReplicationStatus next)
        {
            // Preserve the most informative/non-healthy status if mid-crawl differed, otherwise update latest.
            if (GetSeverity(next.Status) >= GetSeverity(Latest.Status))
            {
                Latest = next;
            }
        }

        public void AddReference(string fileId, string filePath, string fileName, int version)
        {
            _paths.Add(filePath);
            _versions.Add(version);
            if (PrimaryFileId is null || version >= PrimaryVersion)
            {
                PrimaryFileId = fileId;
                PrimaryFileName = fileName;
                PrimaryVersion = version;
            }
        }

        public string GetFilePathSummary()
        {
            if (_paths.Count == 0) return "-";
            var ordered = _paths.OrderBy(p => p, StringComparer.Ordinal).ToList();
            return ordered.Count == 1 ? ordered[0] : $"{ordered[0]} (+{ordered.Count - 1})";
        }

        public string GetVersionSummary()
            => _versions.Count == 0 ? "-" : string.Join(", ", _versions.Select(v => $"v{v}"));

        private static int GetSeverity(ReplicationHealth health) => health switch
        {
            ReplicationHealth.Unavailable => 3,
            ReplicationHealth.UnderReplicated => 2,
            ReplicationHealth.OverReplicated => 1,
            _ => 0
        };
    }

    private sealed record CollectedClusterSnapshot(
        int TotalServersCount,
        int AliveServersCount,
        IReadOnlyList<string> DeadServerIds,
        int? ReplicationFactor,
        Dictionary<string, AggregatedChunkState> ChunksById);
}
