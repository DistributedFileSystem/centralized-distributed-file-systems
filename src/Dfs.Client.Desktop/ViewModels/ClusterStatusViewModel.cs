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

public sealed class ClusterStatusViewModel : ViewModelBase, IDisposable
{
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(3);

    private readonly object _ctsLock = new();
    private readonly IDfsClient _client;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Action? _onOpenRepairProgress;

    private SessionScope? _currentSession;
    private long _sessionGeneration;
    private CancellationTokenSource? _autoRefreshCts;
    private bool _isActive;
    private bool _isDisposed;
    private bool _isLoading;
    private bool _isAutoRefreshEnabled = true;
    private string _errorMessage = "";
    private string _leaderChangeMessage = "";
    private string _lastUpdatedText = "Chưa cập nhật";
    private bool _hasObservedMetadataSnapshot;
    private string? _lastKnownLeaderId;
    private long _lastKnownTerm;

    private int _totalServersCount;
    private int _aliveServersCount;
    private int _deadServersCount;
    private long _totalCapacityBytes;
    private long _aliveCapacityBytes;
    private long _totalFreeBytes;
    private long _totalUsedBytes;
    private int _totalChunksCount;

    public ObservableCollection<UiDataServerItem> DataServers { get; } = [];
    public ObservableCollection<UiMetadataNodeItem> MetadataNodes { get; } = [];

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(HasNoServers));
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

    public string AutoRefreshStatusText => IsAutoRefreshEnabled ? "Đang bật (3s)" : "Đang tắt";

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(HasNoServers));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public string LeaderChangeMessage
    {
        get => _leaderChangeMessage;
        private set
        {
            if (SetProperty(ref _leaderChangeMessage, value))
            {
                OnPropertyChanged(nameof(HasLeaderChange));
            }
        }
    }

    public bool HasLeaderChange => !string.IsNullOrEmpty(_leaderChangeMessage);

    public bool HasMetadataNodes => MetadataNodes.Count > 0;

    public string MetadataClusterSummaryText
    {
        get
        {
            if (MetadataNodes.Count == 0)
            {
                return "1 Metadata Server";
            }

            var leader = MetadataNodes.FirstOrDefault(n => n.IsLeader);
            return leader is not null
                ? $"{MetadataNodes.Count} Nodes · Leader: {leader.NodeId} (Term {leader.Term})"
                : $"{MetadataNodes.Count} Nodes · Chưa có Leader";
        }
    }

    public string MetadataSectionSubtitle => MetadataNodes.Count > 0
        ? $"Đang giám sát {MetadataNodes.Count} Metadata Servers và {DataServers.Count} Data Servers"
        : "Chế độ Stage 1 (1 Metadata Server)";

    public string ChunksSubtitle => HasMetadataNodes
        ? "Tổng bản sao khối dữ liệu"
        : "Tổng khối dữ liệu (Stage 1)";

    public bool HasQuorumWarning
    {
        get
        {
            if (MetadataNodes.Count <= 1)
            {
                return false;
            }

            var quorum = (MetadataNodes.Count / 2) + 1;
            var downCount = MetadataNodes.Count(n => n.IsDown);
            if (downCount > MetadataNodes.Count - quorum)
            {
                return true;
            }

            var allKnown = MetadataNodes.All(n => n.Health != MetadataNodeHealth.Unknown);
            return allKnown && MetadataNodes.Count(n => n.IsAlive) < quorum;
        }
    }

    public bool HasNoServers => !IsLoading && !HasError && DataServers.Count == 0;

    public string LastUpdatedText
    {
        get => _lastUpdatedText;
        private set => SetProperty(ref _lastUpdatedText, value);
    }

    public int TotalServersCount
    {
        get => _totalServersCount;
        private set
        {
            if (SetProperty(ref _totalServersCount, value))
            {
                OnPropertyChanged(nameof(ServerCountSummary));
            }
        }
    }

    public int AliveServersCount
    {
        get => _aliveServersCount;
        private set
        {
            if (SetProperty(ref _aliveServersCount, value))
            {
                OnPropertyChanged(nameof(ServerCountSummary));
                OnPropertyChanged(nameof(AliveBadgeText));
            }
        }
    }

    public int DeadServersCount
    {
        get => _deadServersCount;
        private set
        {
            if (SetProperty(ref _deadServersCount, value))
            {
                OnPropertyChanged(nameof(HasDeadServers));
                OnPropertyChanged(nameof(DeadBadgeText));
                OnPropertyChanged(nameof(DeadServerWarningText));
            }
        }
    }

    public bool HasDeadServers => _deadServersCount > 0;
    public string ServerCountSummary => $"{_aliveServersCount} / {_totalServersCount} Alive";
    public string AliveBadgeText => $"{_aliveServersCount} Alive";
    public string DeadBadgeText => $"{_deadServersCount} Dead";
    public string DeadServerWarningText => $"Cảnh báo: Phát hiện {_deadServersCount} Data Server mất kết nối (Dead)!";

    public long TotalCapacityBytes
    {
        get => _totalCapacityBytes;
        private set
        {
            if (SetProperty(ref _totalCapacityBytes, value))
            {
                OnPropertyChanged(nameof(StorageSummaryText));
            }
        }
    }

    public long TotalFreeBytes
    {
        get => _totalFreeBytes;
        private set
        {
            if (SetProperty(ref _totalFreeBytes, value))
            {
                OnPropertyChanged(nameof(StorageSummaryText));
            }
        }
    }

    public long TotalUsedBytes
    {
        get => _totalUsedBytes;
        private set
        {
            if (SetProperty(ref _totalUsedBytes, value))
            {
                OnPropertyChanged(nameof(ClusterUsagePercent));
                OnPropertyChanged(nameof(ClusterUsagePercentText));
                OnPropertyChanged(nameof(StorageBarColor));
            }
        }
    }

    public double ClusterUsagePercent => _aliveCapacityBytes > 0
        ? Math.Clamp(_totalUsedBytes * 100.0 / _aliveCapacityBytes, 0.0, 100.0)
        : 0.0;

    public string ClusterUsagePercentText => _aliveCapacityBytes > 0 ? $"{ClusterUsagePercent:F1}%" : "--";

    public string StorageBarColor => ClusterUsagePercent >= 90.0 ? "#DC2626" : ClusterUsagePercent >= 80.0 ? "#D97706" : "#0284C7";

    public string StorageSummaryText => _totalCapacityBytes > 0
        ? $"{UiDataServerItem.FormatStorageBytes(_totalFreeBytes)} / {UiDataServerItem.FormatStorageBytes(_totalCapacityBytes)} trống"
        : "--";

    public int TotalChunksCount
    {
        get => _totalChunksCount;
        private set
        {
            if (SetProperty(ref _totalChunksCount, value))
            {
                OnPropertyChanged(nameof(TotalChunksText));
            }
        }
    }

    public string TotalChunksText => $"{_totalChunksCount:N0} chunks";

    private UiNodeDetailModel? _selectedNodeDetail;
    private string? _selectedNodeId;
    private bool _selectedNodeIsMetadata;
    private string _copyLogsFeedback = "";

    public UiNodeDetailModel? SelectedNodeDetail
    {
        get => _selectedNodeDetail;
        private set
        {
            if (SetProperty(ref _selectedNodeDetail, value))
            {
                OnPropertyChanged(nameof(IsNodeDetailOpen));
            }
        }
    }

    public bool IsNodeDetailOpen => _selectedNodeDetail is not null;

    public string CopyLogsFeedback
    {
        get => _copyLogsFeedback;
        set => SetProperty(ref _copyLogsFeedback, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand DismissLeaderChangeCommand { get; }
    public ICommand OpenRepairProgressCommand { get; }
    public ICommand SelectDataServerCommand { get; }
    public ICommand SelectMetadataNodeCommand { get; }
    public ICommand CloseNodeDetailCommand { get; }
    public bool CanOpenRepairProgress => _onOpenRepairProgress is not null;

    public ClusterStatusViewModel(IDfsClient client, Action? onOpenRepairProgress = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _onOpenRepairProgress = onOpenRepairProgress;

        RefreshCommand = new AsyncRelayCommand(async () =>
        {
            var scope = AcquireActiveSession();
            if (scope is not null)
            {
                try
                {
                    await LoadClusterStatusCoreAsync(waitIfBusy: true, scope.Cts.Token, scope.Generation);
                }
                finally
                {
                    ReleaseSessionScope(scope);
                }
            }
            else if (!_isDisposed)
            {
                await LoadClusterStatusCoreAsync(waitIfBusy: true, CancellationToken.None, Volatile.Read(ref _sessionGeneration));
            }
        });
        DismissErrorCommand = new RelayCommand(() => ErrorMessage = "");
        DismissLeaderChangeCommand = new RelayCommand(() => LeaderChangeMessage = "");
        OpenRepairProgressCommand = new RelayCommand(() => _onOpenRepairProgress?.Invoke());
        SelectDataServerCommand = new RelayCommand(param =>
        {
            if (param is UiDataServerItem ds)
            {
                _selectedNodeId = ds.NodeId;
                _selectedNodeIsMetadata = false;
                CopyLogsFeedback = "";
                SelectedNodeDetail = UiNodeDetailModel.FromDataServer(ds);
            }
        });
        SelectMetadataNodeCommand = new RelayCommand(param =>
        {
            if (param is UiMetadataNodeItem mn)
            {
                _selectedNodeId = mn.NodeId;
                _selectedNodeIsMetadata = true;
                CopyLogsFeedback = "";
                var leaderSeq = MetadataNodes.Where(n => n.IsLeader).Select(n => n.AppliedSeq).FirstOrDefault();
                SelectedNodeDetail = UiNodeDetailModel.FromMetadataNode(mn, leaderSeq);
            }
        });
        CloseNodeDetailCommand = new RelayCommand(() =>
        {
            _selectedNodeId = null;
            CopyLogsFeedback = "";
            SelectedNodeDetail = null;
        });
    }

    public async Task ActivateAsync()
    {
        if (_isDisposed) return;

        _isActive = true;
        var scope = ResetSessionScope();
        try
        {
            await LoadClusterStatusCoreAsync(waitIfBusy: true, scope.Cts.Token, scope.Generation);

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

    public Task LoadClusterStatusAsync(CancellationToken cancellationToken = default)
        => LoadClusterStatusCoreAsync(waitIfBusy: true, cancellationToken, Volatile.Read(ref _sessionGeneration));

    private async Task LoadClusterStatusCoreAsync(bool waitIfBusy, CancellationToken cancellationToken, long sessionGeneration)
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

            var details = await _client.ClusterStatusDetailsAsync(effectiveToken);
            var now = DateTime.UtcNow;
            var items = (details.DataServers ?? [])
                .OrderBy(s => s.NodeId, StringComparer.OrdinalIgnoreCase)
                .Select(s => new UiDataServerItem(s, now))
                .ToList();
            var metadataItems = (details.MetadataNodes ?? [])
                .OrderBy(n => n.NodeId, StringComparer.OrdinalIgnoreCase)
                .Select(n => new UiMetadataNodeItem(n))
                .ToList();

            if (IsStaleOrCancelled(sessionGeneration, effectiveToken)) return;

            await RunOnUiThreadAsync(() =>
            {
                if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
                {
                    ApplySnapshot(items, metadataItems);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Expected when auto-refresh is stopped, view is deactivated, or ViewModel is disposed.
        }
        catch (DfsException ex)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
                    {
                        ErrorMessage = $"Không thể tải trạng thái cụm ({ex.Code}): {ex.Message}";
                    }
                });
            }
        }
        catch (Exception ex)
        {
            if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!IsStaleOrCancelled(sessionGeneration, effectiveToken))
                    {
                        ErrorMessage = $"Lỗi kết nối khi tải trạng thái cụm: {ex.Message}";
                    }
                });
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

    private bool IsStaleOrCancelled(long sessionGeneration, CancellationToken effectiveToken)
        => _isDisposed
           || effectiveToken.IsCancellationRequested
           || sessionGeneration != Volatile.Read(ref _sessionGeneration);

    private void ApplySnapshot(IReadOnlyList<UiDataServerItem> items, IReadOnlyList<UiMetadataNodeItem> metadataItems)
    {
        DataServers.Clear();
        foreach (var item in items)
        {
            DataServers.Add(item);
        }

        MetadataNodes.Clear();
        foreach (var node in metadataItems)
        {
            MetadataNodes.Add(node);
        }

        UpdateLeaderTracking(metadataItems);
        OnPropertyChanged(nameof(HasMetadataNodes));
        OnPropertyChanged(nameof(MetadataClusterSummaryText));
        OnPropertyChanged(nameof(MetadataSectionSubtitle));
        OnPropertyChanged(nameof(ChunksSubtitle));
        OnPropertyChanged(nameof(HasQuorumWarning));

        TotalServersCount = items.Count;
        AliveServersCount = items.Count(i => i.IsAlive);
        DeadServersCount = items.Count(i => i.IsDead);

        var aliveCapacity = items.Where(i => i.IsAlive).Sum(i => i.CapacityBytes);
        var aliveFree = items.Where(i => i.IsAlive).Sum(i => i.FreeBytes);
        var aliveUsed = items.Where(i => i.IsAlive).Sum(i => i.UsedBytes);

        _aliveCapacityBytes = aliveCapacity;
        TotalCapacityBytes = items.Sum(i => i.CapacityBytes);
        TotalFreeBytes = aliveFree;
        TotalUsedBytes = aliveUsed;
        OnPropertyChanged(nameof(ClusterUsagePercent));
        OnPropertyChanged(nameof(ClusterUsagePercentText));
        OnPropertyChanged(nameof(StorageBarColor));

        TotalChunksCount = items.Sum(i => i.ChunkCount);
        ErrorMessage = "";
        LastUpdatedText = $"Cập nhật lúc {DateTime.Now:HH:mm:ss}";

        OnPropertyChanged(nameof(HasNoServers));
    }

    private void UpdateLeaderTracking(IReadOnlyList<UiMetadataNodeItem> metadataItems)
    {
        if (metadataItems.Count == 0)
        {
            return;
        }

        var currentLeader = metadataItems.FirstOrDefault(n => n.IsLeader);
        var currentLeaderId = currentLeader?.NodeId;
        var currentTerm = currentLeader?.Term ?? metadataItems.Max(n => n.Term);

        if (!_hasObservedMetadataSnapshot)
        {
            _hasObservedMetadataSnapshot = true;
            _lastKnownLeaderId = currentLeaderId;
            _lastKnownTerm = currentTerm;
            return;
        }

        if (!string.IsNullOrWhiteSpace(currentLeaderId))
        {
            if (!string.IsNullOrWhiteSpace(_lastKnownLeaderId) &&
                !string.Equals(_lastKnownLeaderId, currentLeaderId, StringComparison.OrdinalIgnoreCase))
            {
                LeaderChangeMessage = $"Đã chuyển Leader từ {_lastKnownLeaderId} sang {currentLeaderId} (Term {currentTerm}).";
            }
            else if (string.IsNullOrWhiteSpace(_lastKnownLeaderId))
            {
                LeaderChangeMessage = $"Đã bầu Leader mới: {currentLeaderId} (Term {currentTerm}).";
            }

            _lastKnownLeaderId = currentLeaderId;
            _lastKnownTerm = currentTerm;
        }
        else if (currentTerm > _lastKnownTerm)
        {
            _lastKnownTerm = currentTerm;
        }

        if (!string.IsNullOrWhiteSpace(_selectedNodeId))
        {
            if (_selectedNodeIsMetadata)
            {
                var mn = MetadataNodes.FirstOrDefault(n => string.Equals(n.NodeId, _selectedNodeId, StringComparison.OrdinalIgnoreCase));
                if (mn is not null)
                {
                    var leaderSeq = MetadataNodes.Where(n => n.IsLeader).Select(n => n.AppliedSeq).FirstOrDefault();
                    SelectedNodeDetail = UiNodeDetailModel.FromMetadataNode(mn, leaderSeq);
                }
            }
            else
            {
                var ds = DataServers.FirstOrDefault(s => string.Equals(s.NodeId, _selectedNodeId, StringComparison.OrdinalIgnoreCase));
                if (ds is not null)
                {
                    SelectedNodeDetail = UiNodeDetailModel.FromDataServer(ds);
                }
            }
        }
    }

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
        using var timer = new PeriodicTimer(AutoRefreshInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!_isActive || !_isAutoRefreshEnabled || _isDisposed)
                    break;

                var scope = AcquireActiveSession();
                if (scope is null)
                    break;

                try
                {
                    using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Cts.Token);
                    await LoadClusterStatusCoreAsync(waitIfBusy: false, tickCts.Token, scope.Generation);
                }
                finally
                {
                    ReleaseSessionScope(scope);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal termination when Deactivate() or Dispose() cancels the loop.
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
        _disposeCts.Cancel();
        // Intentionally not disposing _loadGate or _disposeCts: in-flight loads may still
        // unwind through finally/Release() or link _disposeCts.Token after Dispose().
    }

    private sealed class SessionScope(long generation)
    {
        public CancellationTokenSource Cts { get; } = new();
        public long Generation { get; } = generation;
        public int RefCount { get; set; } = 1;
        public bool Cancelled { get; set; }
    }
}
