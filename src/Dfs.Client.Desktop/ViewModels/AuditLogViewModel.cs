using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class AuditLogViewModel : ViewModelBase
{
    private readonly IDfsClient _client;
    private string _userFilter = "";
    private DateTime? _fromDate;
    private DateTime? _toDate;
    private string _statusFilter = "all"; // "all" | "allowed" | "denied"
    private int _selectedLimit = 100;
    private bool _isBusy;
    private bool _loadFailed;
    private string _statusMessage = "";
    private bool _statusIsError;

    public ObservableCollection<UiAuditEntryItem> Entries { get; } = [];
    public IReadOnlyList<int> LimitOptions { get; } = [50, 100, 500, 1000];

    public string UserFilter
    {
        get => _userFilter;
        set => SetProperty(ref _userFilter, value);
    }

    public DateTime? FromDate
    {
        get => _fromDate;
        set => SetProperty(ref _fromDate, value);
    }

    public DateTime? ToDate
    {
        get => _toDate;
        set => SetProperty(ref _toDate, value);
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

            return query.OrderByDescending(e => e.Seq);
        }
    }

    public string TotalCountText => FilteredEntries.Count().ToString();
    public string AllowedCountText => FilteredEntries.Count(e => e.Allowed).ToString();
    public string DeniedCountText => FilteredEntries.Count(e => !e.Allowed).ToString();
    public bool HasActiveFilters => !string.IsNullOrWhiteSpace(_userFilter)
        || _fromDate.HasValue
        || _toDate.HasValue
        || _statusFilter != "all";
    public bool IsEmpty => !IsBusy && !FilteredEntries.Any();
    public bool IsLoadErrorState => !IsBusy && _loadFailed && !FilteredEntries.Any();
    public bool IsFilterEmptyState => !IsBusy && !_loadFailed && !FilteredEntries.Any() && HasActiveFilters;
    public bool IsNoEntriesEmptyState => !IsBusy && !_loadFailed && !FilteredEntries.Any() && !HasActiveFilters;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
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

        RefreshCommand = new RelayCommand(async () => await LoadAuditAsync());
        ApplyFilterCommand = new RelayCommand(async () => await LoadAuditAsync());
        ClearFilterCommand = new RelayCommand(async () =>
        {
            UserFilter = "";
            FromDate = null;
            ToDate = null;
            StatusFilter = "all";
            SelectedLimit = 100;
            await LoadAuditAsync();
        });
        ApplyDatePresetCommand = new RelayCommand(async param =>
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
    }

    public async Task LoadAuditAsync()
    {
        if (IsBusy) return;

        if (!TryParseDateBounds(out var fromUtc, out var toUtc, out var dateError))
        {
            SetStatus(dateError, isError: true);
            return;
        }

        IsBusy = true;
        _loadFailed = false;
        StatusMessage = "";
        StatusIsError = false;

        try
        {
            var userId = string.IsNullOrWhiteSpace(UserFilter) ? null : UserFilter.Trim();
            var raw = await _client.ListAuditAsync(fromUtc, toUtc, userId, SelectedLimit);

            Entries.Clear();
            foreach (var entry in raw.OrderByDescending(e => e.Seq))
            {
                Entries.Add(new UiAuditEntryItem(entry));
            }

            NotifyEntriesChanged();
        }
        catch (NotSupportedException)
        {
            LoadFallbackEntries();
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Forbidden)
        {
            _loadFailed = true;
            Entries.Clear();
            NotifyEntriesChanged();
            SetStatus("Bạn không có quyền 'audit.view' để xem nhật ký kiểm toán hệ thống.", isError: true);
        }
        catch (DfsException ex)
        {
            _loadFailed = true;
            SetStatus($"Không thể tải nhật ký kiểm toán: {ex.Message} ({ex.Code})", isError: true);
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            SetStatus($"Lỗi tải nhật ký kiểm toán: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
            NotifyEmptyStates();
        }
    }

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

    private void NotifyEntriesChanged()
    {
        OnPropertyChanged(nameof(FilteredEntries));
        OnPropertyChanged(nameof(TotalCountText));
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
