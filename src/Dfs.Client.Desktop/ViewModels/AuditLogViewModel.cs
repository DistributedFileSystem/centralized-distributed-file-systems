using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class AuditLogViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private readonly Dictionary<string, string> _userNamesById = new(StringComparer.Ordinal);
    private string _userFilter = "";
    private UiAuditUserOption? _selectedUserOption;
    private bool _isRebuildingUserOptions;
    private string _searchKeyword = "";
    private DateTime? _fromDate;
    private DateTime? _toDate;
    private string _statusFilter = "all"; // "all" | "allowed" | "denied"
    private UiAuditActionFilterOption _selectedActionFilter = DefaultActionFilterOptions[0];
    private UiAuditEntryItem? _selectedEntry;

    public UiAuditEntryItem? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (SetProperty(ref _selectedEntry, value))
            {
                OnPropertyChanged(nameof(IsDetailOpen));
            }
        }
    }

    public bool IsDetailOpen => _selectedEntry is not null;
    public ICommand CloseDetailCommand { get; }

    private static readonly IReadOnlyList<UiAuditActionFilterOption> DefaultActionFilterOptions =
    [
        new("all", "Tất cả hành động"),
        new("download", "Tải xuống (Download)"),
        new("upload", "Tải lên (Upload)"),
        new("file", "Tệp & Thư mục"),
        new("auth", "Đăng nhập / Xuất"),
        new("admin", "Quản trị & Quyền")
    ];

    public IReadOnlyList<UiAuditActionFilterOption> ActionFilterOptions => DefaultActionFilterOptions;

    public UiAuditActionFilterOption SelectedActionFilter
    {
        get => _selectedActionFilter;
        set
        {
            var next = value ?? DefaultActionFilterOptions[0];
            if (SetProperty(ref _selectedActionFilter, next))
            {
                NotifyEntriesChanged();
            }
        }
    }
    private int _selectedLimit = 100;
    private bool _isBusy;
    private bool _loadFailed;
    private string _statusMessage = "";
    private bool _statusIsError;
    private int _loadGeneration;
    private CancellationTokenSource? _loadCts;

    public ObservableCollection<UiAuditEntryItem> Entries { get; } = [];
    public ObservableCollection<UiAuditUserOption> UserFilterOptions { get; } = [];
    public IReadOnlyList<int> LimitOptions { get; } = [50, 100, 500, 1000];

    public string UserFilter
    {
        get => _userFilter;
        set
        {
            if (SetProperty(ref _userFilter, value))
            {
                SyncSelectedUserOptionFromFilter();
            }
        }
    }

    public UiAuditUserOption? SelectedUserOption
    {
        get => _selectedUserOption;
        set
        {
            if (_isRebuildingUserOptions)
            {
                SetProperty(ref _selectedUserOption, value);
                return;
            }

            if (value is null)
            {
                // Ignore transient null emitted by ComboBox during ItemsSource updates.
                return;
            }

            if (SetProperty(ref _selectedUserOption, value))
            {
                var nextFilter = value.UserId ?? "";
                if (!string.Equals(_userFilter, nextFilter, StringComparison.Ordinal))
                {
                    _userFilter = nextFilter;
                    OnPropertyChanged(nameof(UserFilter));
                }
            }
        }
    }

    public string SearchKeyword
    {
        get => _searchKeyword;
        set
        {
            if (SetProperty(ref _searchKeyword, value))
            {
                NotifyEntriesChanged();
            }
        }
    }

    public DateTime? FromDate
    {
        get => _fromDate;
        set
        {
            if (SetProperty(ref _fromDate, value))
            {
                NotifyEmptyStates();
            }
        }
    }

    public DateTime? ToDate
    {
        get => _toDate;
        set
        {
            if (SetProperty(ref _toDate, value))
            {
                NotifyEmptyStates();
            }
        }
    }

    public string StatusFilter
    {
        get => _statusFilter;
        set
        {
            if (SetProperty(ref _statusFilter, value))
            {
                OnPropertyChanged(nameof(IsAllStatus));
                OnPropertyChanged(nameof(IsAllowedStatus));
                OnPropertyChanged(nameof(IsDeniedStatus));
                OnPropertyChanged(nameof(AllStatusBackground));
                OnPropertyChanged(nameof(AllowedStatusBackground));
                OnPropertyChanged(nameof(DeniedStatusBackground));
                NotifyEntriesChanged();
            }
        }
    }

    public bool IsAllStatus => _statusFilter == "all";
    public bool IsAllowedStatus => _statusFilter == "allowed";
    public bool IsDeniedStatus => _statusFilter == "denied";
    public string AllStatusBackground => IsAllStatus ? "#E0F2FE" : "#F1F5F9";
    public string AllowedStatusBackground => IsAllowedStatus ? "#DCFCE7" : "#F1F5F9";
    public string DeniedStatusBackground => IsDeniedStatus ? "#FEE2E2" : "#F1F5F9";

    public int SelectedLimit
    {
        get => _selectedLimit;
        set => SetProperty(ref _selectedLimit, Math.Clamp(value, 1, 1000));
    }

    public IEnumerable<UiAuditEntryItem> FilteredEntries
    {
        get
        {
            IEnumerable<UiAuditEntryItem> query = Entries;
            if (_statusFilter == "allowed")
                query = query.Where(e => e.Allowed);
            else if (_statusFilter == "denied")
                query = query.Where(e => !e.Allowed);

            if (!string.Equals(_selectedActionFilter.Key, "all", StringComparison.Ordinal))
                query = query.Where(e => e.MatchesActionFilter(_selectedActionFilter.Key));

            if (!string.IsNullOrWhiteSpace(_searchKeyword))
            {
                var kw = _searchKeyword.Trim();
                query = query.Where(e =>
                    e.Action.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || e.ActionDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || e.Target.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || e.UserDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || e.UserId.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || e.SeqText.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }

            return query.OrderByDescending(e => e.Seq);
        }
    }

    public string TotalCountText => FilteredEntries.Count().ToString();
    public string LoadedCountText => Entries.Count.ToString();
    public string AllowedCountText => Entries.Count(e => e.Allowed).ToString();
    public string DeniedCountText => Entries.Count(e => !e.Allowed).ToString();
    public bool HasActiveFilters => !string.IsNullOrWhiteSpace(_userFilter)
        || !string.IsNullOrWhiteSpace(_searchKeyword)
        || _fromDate.HasValue
        || _toDate.HasValue
        || _statusFilter != "all"
        || !string.Equals(_selectedActionFilter.Key, "all", StringComparison.Ordinal);
    public bool IsEmpty => !IsBusy && !FilteredEntries.Any();
    public bool IsLoadErrorState => !IsBusy && _loadFailed && !FilteredEntries.Any();
    public bool IsFilterEmptyState => !IsBusy && !_loadFailed && !FilteredEntries.Any() && HasActiveFilters;
    public bool IsNoEntriesEmptyState => !IsBusy && !_loadFailed && !FilteredEntries.Any() && !HasActiveFilters;
    public bool CanInteract => !IsBusy;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanInteract));
                NotifyEmptyStates();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        set
        {
            if (SetProperty(ref _statusIsError, value))
            {
                OnPropertyChanged(nameof(StatusBackground));
                OnPropertyChanged(nameof(StatusBorderBrush));
                OnPropertyChanged(nameof(StatusForeground));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_statusMessage);
    public string StatusBackground => _statusIsError ? "#FEF2F2" : "#ECFDF5";
    public string StatusBorderBrush => _statusIsError ? "#FCA5A5" : "#A7F3D0";
    public string StatusForeground => _statusIsError ? "#991B1B" : "#065F46";

    public ICommand RefreshCommand { get; }
    public ICommand ApplyFilterCommand { get; }
    public ICommand ClearFilterCommand { get; }
    public ICommand ApplyDatePresetCommand { get; }
    public ICommand SetStatusFilterCommand { get; }
    public ICommand DismissStatusCommand { get; }

    public AuditLogViewModel(IDfsClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));

        var allOption = new UiAuditUserOption(null, "Tất cả người dùng");
        UserFilterOptions.Add(allOption);
        _selectedUserOption = allOption;

        RefreshCommand = new AsyncRelayCommand(async () => await LoadAuditAsync());
        ApplyFilterCommand = new AsyncRelayCommand(async () => await LoadAuditAsync());
        ClearFilterCommand = new AsyncRelayCommand(async () =>
        {
            UserFilter = "";
            SearchKeyword = "";
            FromDate = null;
            ToDate = null;
            StatusFilter = "all";
            SelectedActionFilter = DefaultActionFilterOptions[0];
            SelectedLimit = 100;
            await LoadAuditAsync();
        });
        ApplyDatePresetCommand = new AsyncRelayCommand(async param =>
        {
            if (param is not string preset) return;
            var today = DateTime.Today;
            switch (preset)
            {
                case "today":
                    FromDate = today;
                    ToDate = today;
                    break;
                case "7d":
                    FromDate = today.AddDays(-6);
                    ToDate = today;
                    break;
                case "30d":
                    FromDate = today.AddDays(-29);
                    ToDate = today;
                    break;
                default:
                    FromDate = null;
                    ToDate = null;
                    break;
            }
            await LoadAuditAsync();
        });
        SetStatusFilterCommand = new RelayCommand(param =>
        {
            if (param is string filter)
            {
                StatusFilter = filter;
            }
        });
        DismissStatusCommand = new RelayCommand(() => StatusMessage = "");
        CloseDetailCommand = new RelayCommand(() => SelectedEntry = null);
    }

    public async Task LoadAuditAsync()
    {
        if (!TryParseDateBounds(out var fromUtc, out var toUtc, out var dateError))
        {
            SetStatus(dateError, isError: true);
            return;
        }

        var gen = Interlocked.Increment(ref _loadGeneration);
        var previousCts = Interlocked.Exchange(ref _loadCts, new CancellationTokenSource());
        try { previousCts?.Cancel(); } catch { }
        previousCts?.Dispose();
        var ct = _loadCts!.Token;

        IsBusy = true;
        _loadFailed = false;
        StatusMessage = "";
        StatusIsError = false;

        try
        {
            await TryRefreshUserDirectoryAsync();
            if (gen != Volatile.Read(ref _loadGeneration) || ct.IsCancellationRequested)
            {
                return;
            }

            var userId = string.IsNullOrWhiteSpace(UserFilter) ? null : UserFilter.Trim();
            var raw = await _client.ListAuditAsync(fromUtc, toUtc, userId, SelectedLimit, ct);
            if (gen != Volatile.Read(ref _loadGeneration) || ct.IsCancellationRequested)
            {
                return;
            }

            Entries.Clear();
            foreach (var entry in raw.OrderByDescending(e => e.Seq))
            {
                _userNamesById.TryGetValue(entry.UserId, out var username);
                Entries.Add(new UiAuditEntryItem(entry, username));
            }

            RebuildUserFilterOptions();
            NotifyEntriesChanged();
        }
        catch (OperationCanceledException) when (gen != Volatile.Read(ref _loadGeneration))
        {
            // Superseded by a newer filter load.
        }
        catch (NotSupportedException ex)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            Debug.WriteLine($"[AuditLog] ListAuditAsync not supported: {ex}");
            if (IsDemoFakeClient(_client))
            {
                LoadFallbackEntries();
                RebuildUserFilterOptions();
                SetStatus("Đang hiển thị dữ liệu mẫu chế độ demo (không phải nhật ký máy chủ thật).", isError: false);
            }
            else
            {
                HandleLoadFailure("Máy chủ hiện chưa hỗ trợ tính năng xem nhật ký kiểm toán.");
            }
        }
        catch (DfsException ex)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            Debug.WriteLine($"[AuditLog] DfsException ({ex.Code}): {ex.Message}");
            HandleLoadFailure(MapAuditErrorMessage(ex));
        }
        catch (Exception ex)
        {
            if (gen != Volatile.Read(ref _loadGeneration)) return;
            Debug.WriteLine($"[AuditLog] Unexpected error loading audit log: {ex}");
            HandleLoadFailure(MapAuditErrorMessage(ex));
        }
        finally
        {
            if (gen == Volatile.Read(ref _loadGeneration))
            {
                IsBusy = false;
                NotifyEmptyStates();
            }
        }
    }

    private void HandleLoadFailure(string userFriendlyMessage)
    {
        _loadFailed = true;
        Entries.Clear();
        NotifyEntriesChanged();
        SetStatus(userFriendlyMessage, isError: true);
    }

    private static bool IsDemoFakeClient(IDfsClient client) =>
        string.Equals(client.GetType().Namespace, "Dfs.Fakes", StringComparison.Ordinal);

    private static string MapAuditErrorMessage(Exception ex) => ex switch
    {
        DfsException { Code: ErrorCode.Forbidden } =>
            "Bạn không có quyền 'audit.view' để xem nhật ký kiểm toán hệ thống.",
        DfsException { Code: ErrorCode.Unauthorized } =>
            "Phiên đăng nhập đã hết hạn hoặc không hợp lệ. Vui lòng đăng nhập lại.",
        DfsException { Code: ErrorCode.Unavailable } =>
            "Máy chủ kiểm toán hiện không khả dụng. Vui lòng thử lại sau.",
        DfsException { Code: ErrorCode.BadRequest } =>
            "Tham số lọc nhật ký kiểm toán không hợp lệ. Vui lòng kiểm tra lại bộ lọc.",
        DfsException { Code: ErrorCode.Internal } =>
            "Máy chủ gặp sự cố nội bộ khi tải nhật ký kiểm toán. Vui lòng thử lại sau.",
        DfsException =>
            "Không thể tải nhật ký kiểm toán từ máy chủ. Vui lòng thử lại.",
        TimeoutException or IOException or SocketException =>
            "Không thể kết nối tới máy chủ để tải nhật ký kiểm toán. Vui lòng kiểm tra kết nối mạng và thử lại.",
        _ =>
            "Đã xảy ra lỗi khi tải nhật ký kiểm toán. Vui lòng thử lại."
    };

    private bool TryParseDateBounds(out DateTime? fromUtc, out DateTime? toUtc, out string error)
    {
        fromUtc = FromDate.HasValue
            ? DateTime.SpecifyKind(FromDate.Value.Date, DateTimeKind.Local).ToUniversalTime()
            : null;
        toUtc = ToDate.HasValue
            ? DateTime.SpecifyKind(ToDate.Value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Local).ToUniversalTime()
            : null;
        error = "";

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            error = "'Từ ngày' không được lớn hơn 'Đến ngày'.";
            return false;
        }

        return true;
    }

    private void LoadFallbackEntries()
    {
        var now = DateTime.UtcNow;
        var sample = new[]
        {
            new AuditEntry(142, now.AddMinutes(-2), "u-demo", "CreateUpload", "/projects/dfs/report.pdf", true),
            new AuditEntry(141, now.AddMinutes(-5), "u-guest", "DeleteItem", "/finance/salaries.xlsx", false),
            new AuditEntry(140, now.AddMinutes(-12), "u-admin", "CreateGrant", "/projects/alpha", true),
            new AuditEntry(139, now.AddMinutes(-20), "u-tan", "Login", "session", false)
        };

        var userFilter = string.IsNullOrWhiteSpace(UserFilter) ? null : UserFilter.Trim();

        Entries.Clear();
        foreach (var entry in sample)
        {
            if (userFilter != null && !entry.UserId.Contains(userFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            Entries.Add(new UiAuditEntryItem(entry));
        }

        NotifyEntriesChanged();
    }

    private async Task TryRefreshUserDirectoryAsync()
    {
        try
        {
            var users = await _client.ListUsersAsync();
            _userNamesById.Clear();
            foreach (var user in users)
            {
                _userNamesById[user.Id] = user.Username;
            }
        }
        catch (NotSupportedException)
        {
            // Client or server does not expose ListUsers; fallback to raw UserId.
        }
        catch (DfsException ex) when (ex.Code is ErrorCode.Forbidden or ErrorCode.Unauthorized or ErrorCode.BadRequest)
        {
            // Auditor or restricted accounts may not have user.manage permission; fallback to raw UserId.
            Debug.WriteLine($"[AuditLog] Skipping user directory lookup ({ex.Code}): {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or SocketException)
        {
            // Transient network error while enriching usernames should not block audit log retrieval.
            Debug.WriteLine($"[AuditLog] User directory lookup network error: {ex.Message}");
        }
    }

    private void RebuildUserFilterOptions()
    {
        var preservedFilter = _userFilter;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var options = new List<UiAuditUserOption>
        {
            new(null, "Tất cả người dùng")
        };

        foreach (var kv in _userNamesById.OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (seenIds.Add(kv.Key))
            {
                options.Add(new UiAuditUserOption(kv.Key, $"{kv.Value} ({kv.Key})"));
            }
        }

        foreach (var entry in Entries)
        {
            if (seenIds.Add(entry.UserId))
            {
                options.Add(new UiAuditUserOption(entry.UserId, entry.UserId));
            }
        }

        if (!string.IsNullOrWhiteSpace(preservedFilter))
        {
            var trimmedFilter = preservedFilter.Trim();
            if (seenIds.Add(trimmedFilter))
            {
                options.Add(new UiAuditUserOption(trimmedFilter, trimmedFilter));
            }
        }

        _isRebuildingUserOptions = true;
        try
        {
            UserFilterOptions.Clear();
            foreach (var opt in options)
            {
                UserFilterOptions.Add(opt);
            }

            _userFilter = preservedFilter;
            SyncSelectedUserOptionFromFilter();
        }
        finally
        {
            _isRebuildingUserOptions = false;
        }
    }

    private void SyncSelectedUserOptionFromFilter()
    {
        var trimmed = string.IsNullOrWhiteSpace(_userFilter) ? null : _userFilter.Trim();
        var match = UserFilterOptions.FirstOrDefault(o => string.Equals(o.UserId, trimmed, StringComparison.Ordinal))
            ?? UserFilterOptions.FirstOrDefault();

        if (!Equals(_selectedUserOption, match))
        {
            _selectedUserOption = match;
            OnPropertyChanged(nameof(SelectedUserOption));
        }
    }

    private void NotifyEntriesChanged()
    {
        OnPropertyChanged(nameof(FilteredEntries));
        OnPropertyChanged(nameof(TotalCountText));
        OnPropertyChanged(nameof(LoadedCountText));
        OnPropertyChanged(nameof(AllowedCountText));
        OnPropertyChanged(nameof(DeniedCountText));
        NotifyEmptyStates();
    }

    private void NotifyEmptyStates()
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsLoadErrorState));
        OnPropertyChanged(nameof(IsFilterEmptyState));
        OnPropertyChanged(nameof(IsNoEntriesEmptyState));
    }

    private void SetStatus(string message, bool isError)
    {
        StatusIsError = isError;
        StatusMessage = message;
    }
}
