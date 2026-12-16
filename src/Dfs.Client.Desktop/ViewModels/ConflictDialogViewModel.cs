using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Desktop.Models;
using Dfs.Client.Desktop.Services;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class ConflictDialogViewModel : ViewModelBase, IDisposable
{
    private readonly IConflictResolutionService? _service;
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private ConflictContext? _context;
    private TaskCompletionSource<ConflictResolutionResult>? _pendingTcs;
    private CancellationTokenSource? _operationCts;
    private bool _disposed;

    private bool _isOpen;
    private bool _isLoadingServerInfo;
    private bool _isSubmitting;
    private bool _isReloadConfirmationVisible;
    private ConflictResolutionChoice _selectedChoice = ConflictResolutionChoice.SaveAsCopy;

    private string _filePath = "";
    private string _conflictBannerMessage = "";
    private int _baseVersion;
    private DateTime? _baseFetchedAt;
    private long _localSizeBytes;
    private DateTime? _localModifiedAt;
    private string? _localSha256;

    private int _serverVersion;
    private long? _serverSizeBytes;
    private string? _serverModifiedBy;
    private DateTime? _serverModifiedAt;
    private string? _serverSha256;

    private string _copyFileName = "";
    private string _copyNameError = "";
    private string _actionErrorMessage = "";

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public bool IsLoadingServerInfo
    {
        get => _isLoadingServerInfo;
        private set => SetProperty(ref _isLoadingServerInfo, value);
    }

    public bool IsSubmitting
    {
        get => _isSubmitting;
        private set
        {
            if (SetProperty(ref _isSubmitting, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool IsReloadConfirmationVisible
    {
        get => _isReloadConfirmationVisible;
        private set
        {
            if (SetProperty(ref _isReloadConfirmationVisible, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public ConflictResolutionChoice SelectedChoice
    {
        get => _selectedChoice;
        set
        {
            if (SetProperty(ref _selectedChoice, value))
            {
                if (value == ConflictResolutionChoice.SaveAsCopy)
                {
                    IsReloadConfirmationVisible = false;
                }
                OnPropertyChanged(nameof(IsSaveAsCopySelected));
                OnPropertyChanged(nameof(IsReloadSelected));
                RaiseCommandStates();
            }
        }
    }

    public bool IsSaveAsCopySelected
    {
        get => _selectedChoice == ConflictResolutionChoice.SaveAsCopy;
        set
        {
            if (value) SelectedChoice = ConflictResolutionChoice.SaveAsCopy;
        }
    }

    public bool IsReloadSelected
    {
        get => _selectedChoice == ConflictResolutionChoice.ReloadLatest;
        set
        {
            if (value) SelectedChoice = ConflictResolutionChoice.ReloadLatest;
        }
    }

    public string FilePath
    {
        get => _filePath;
        private set => SetProperty(ref _filePath, value);
    }

    public string ConflictBannerMessage
    {
        get => _conflictBannerMessage;
        private set => SetProperty(ref _conflictBannerMessage, value);
    }

    public string CopyFileName
    {
        get => _copyFileName;
        set
        {
            if (SetProperty(ref _copyFileName, value))
            {
                ValidateCopyFileName();
                ActionErrorMessage = "";
                RaiseCommandStates();
            }
        }
    }

    public string CopyNameError
    {
        get => _copyNameError;
        private set
        {
            if (SetProperty(ref _copyNameError, value))
            {
                OnPropertyChanged(nameof(HasCopyNameError));
            }
        }
    }

    public bool HasCopyNameError => !string.IsNullOrEmpty(_copyNameError);

    public string ActionErrorMessage
    {
        get => _actionErrorMessage;
        private set
        {
            if (SetProperty(ref _actionErrorMessage, value))
            {
                OnPropertyChanged(nameof(HasActionError));
            }
        }
    }

    public bool HasActionError => !string.IsNullOrEmpty(_actionErrorMessage);

    public string BaseVersionText => _baseVersion > 0 ? $"v{_baseVersion}" : "Tệp mới (v0)";
    public string BaseFetchedAtText => _baseFetchedAt.HasValue
        ? _baseFetchedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : "Không rõ";
    public string LocalSizeText => FormatBytes(_localSizeBytes);
    public string LocalModifiedAtText => _localModifiedAt.HasValue
        ? _localModifiedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : "Hiện tại";
    public string LocalSha256Text => string.IsNullOrWhiteSpace(_localSha256) ? "Chưa tính toán" : _localSha256;

    public string ServerVersionText => _serverVersion > 0 ? $"v{_serverVersion}" : "Chưa rõ";
    public string ServerAuthorText => string.IsNullOrWhiteSpace(_serverModifiedBy) ? "Người dùng khác" : _serverModifiedBy;
    public string ServerSizeText => _serverSizeBytes.HasValue ? FormatBytes(_serverSizeBytes.Value) : "Đang cập nhật...";
    public string ServerModifiedAtText => _serverModifiedAt.HasValue
        ? _serverModifiedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : "Không rõ";
    public string ServerSha256Text => string.IsNullOrWhiteSpace(_serverSha256) ? "Chưa có từ metadata" : _serverSha256;

    public bool HasSizeDifference => _serverSizeBytes.HasValue && _serverSizeBytes.Value != _localSizeBytes;
    public bool HasTimeDifference => _serverModifiedAt.HasValue && _localModifiedAt.HasValue && _serverModifiedAt.Value != _localModifiedAt.Value;

    public bool CanSaveAsCopy => IsSaveAsCopySelected && !IsSubmitting && !HasCopyNameError;
    public bool CanRequestReload => IsReloadSelected && !IsSubmitting && !IsReloadConfirmationVisible;
    public bool CanConfirmReload => IsReloadSelected && !IsSubmitting && IsReloadConfirmationVisible;

    public string ReloadWarningText =>
        $"Hủy bỏ dữ liệu bạn vừa tải lên và tải phiên bản {ServerVersionText} của '{ServerAuthorText}' về máy. Các thay đổi cục bộ chưa lưu sẽ bị thay thế.";

    public ICommand SelectSaveAsCopyCommand { get; }
    public ICommand SelectReloadCommand { get; }
    public ICommand ConfirmSaveAsCopyCommand { get; }
    public ICommand RequestReloadCommand { get; }
    public ICommand ConfirmReloadCommand { get; }
    public ICommand CancelReloadConfirmationCommand { get; }
    public ICommand CancelCommand { get; }

    public ConflictDialogViewModel(IConflictResolutionService? service = null)
    {
        _service = service;

        SelectSaveAsCopyCommand = new RelayCommand(() => SelectedChoice = ConflictResolutionChoice.SaveAsCopy);
        SelectReloadCommand = new RelayCommand(() => SelectedChoice = ConflictResolutionChoice.ReloadLatest);

        ConfirmSaveAsCopyCommand = new AsyncRelayCommand(
            ExecuteSaveAsCopyAsync,
            () => CanSaveAsCopy);

        RequestReloadCommand = new RelayCommand(
            _ =>
            {
                ActionErrorMessage = "";
                IsReloadConfirmationVisible = true;
            },
            _ => CanRequestReload);

        ConfirmReloadCommand = new AsyncRelayCommand(
            ExecuteReloadAsync,
            () => CanConfirmReload);

        CancelReloadConfirmationCommand = new RelayCommand(
            _ => IsReloadConfirmationVisible = false,
            _ => !IsSubmitting);

        CancelCommand = new RelayCommand(ExecuteCancel);
    }

    public async Task<ConflictResolutionResult> OpenAsync(ConflictContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_disposed)
        {
            return new ConflictResolutionResult(null);
        }

        await _dialogGate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return new ConflictResolutionResult(null);
            }

            _operationCts?.Cancel();
            _operationCts?.Dispose();
            _operationCts = new CancellationTokenSource();

            var tcs = new TaskCompletionSource<ConflictResolutionResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTcs = tcs;

            _context = context;
            ApplyContext(context);
            IsOpen = true;

            _ = LoadServerInfoAsync(context, _operationCts.Token);
            return await tcs.Task;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private void ApplyContext(ConflictContext context)
    {
        FilePath = context.FilePath;
        _baseVersion = context.BaseVersion;
        _baseFetchedAt = context.BaseFetchedAt;
        _localSizeBytes = context.LocalSizeBytes;
        _localModifiedAt = context.LocalModifiedAt;
        _localSha256 = context.LocalSha256;

        _serverVersion = context.ServerVersion;
        _serverSizeBytes = context.ServerSizeBytes;
        _serverModifiedBy = context.ServerModifiedBy;
        _serverModifiedAt = context.ServerModifiedAt;
        _serverSha256 = context.ServerSha256;

        ConflictBannerMessage = string.IsNullOrWhiteSpace(context.ErrorMessage)
            ? $"CommitUpload(baseVersion={context.BaseVersion}) bị từ chối với mã lỗi Conflict vì tệp tin đã thay đổi trên máy chủ."
            : $"Mã lỗi Conflict (baseVersion={context.BaseVersion}): {context.ErrorMessage}";

        SelectedChoice = ConflictResolutionChoice.SaveAsCopy;
        IsReloadConfirmationVisible = false;
        ActionErrorMessage = "";
        CopyFileName = BuildDefaultCopyFileName(Path.GetFileName(context.FilePath));

        NotifyAllComparisonProperties();
        ValidateCopyFileName();
        RaiseCommandStates();
    }

    private async Task LoadServerInfoAsync(ConflictContext context, CancellationToken ct)
    {
        if (_service == null) return;

        IsLoadingServerInfo = true;
        try
        {
            var info = await _service.FetchServerInfoAsync(
                context.FilePath,
                context.ServerVersion > 0 ? context.ServerVersion : null,
                ct);

            if (info != null && !ct.IsCancellationRequested)
            {
                if (info.CurrentVersion > 0) _serverVersion = info.CurrentVersion;
                if (info.SizeBytes.HasValue) _serverSizeBytes = info.SizeBytes;
                if (!string.IsNullOrWhiteSpace(info.ModifiedBy)) _serverModifiedBy = info.ModifiedBy;
                if (info.ModifiedAt.HasValue) _serverModifiedAt = info.ModifiedAt;
                NotifyAllComparisonProperties();
            }
        }
        catch (OperationCanceledException)
        {
            // Dialog closed or reopened.
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoadingServerInfo = false;
            }
        }
    }

    private async Task ExecuteSaveAsCopyAsync()
    {
        if (_context == null || !CanSaveAsCopy) return;

        ValidateCopyFileName();
        if (HasCopyNameError) return;

        if (_service == null)
        {
            ActionErrorMessage = "Chưa cấu hình dịch vụ kết nối máy chủ (IConflictResolutionService).";
            return;
        }

        if (_context.OpenLocalContent == null)
        {
            ActionErrorMessage = "Không có luồng dữ liệu cục bộ để tải lên bản sao mới.";
            return;
        }

        var parentDir = GetParentDirectory(_context.FilePath);
        var trimmedName = CopyFileName.Trim();
        var newPath = parentDir == "/" ? $"/{trimmedName}" : $"{parentDir}/{trimmedName}";

        IsSubmitting = true;
        ActionErrorMessage = "";

        try
        {
            var ct = _operationCts?.Token ?? CancellationToken.None;
            await using var contentStream = _context.OpenLocalContent();
            var commitResponse = await _service.SaveAsCopyAsync(newPath, contentStream, ct);

            CloseWithResult(new ConflictResolutionResult(
                ConflictResolutionChoice.SaveAsCopy,
                ResolvedPath: commitResponse.Item.Path,
                NewVersion: commitResponse.Version));
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user closing dialog.
        }
        catch (NotSupportedException ex)
        {
            ActionErrorMessage = $"Backend/Client hiện tại chưa hỗ trợ thao tác tải lên: {ex.Message}";
        }
        catch (DfsException ex)
        {
            ActionErrorMessage = ex.Code switch
            {
                ErrorCode.AlreadyExists or ErrorCode.Conflict => $"Tệp '{trimmedName}' đã tồn tại trên máy chủ. Vui lòng chọn tên khác.",
                ErrorCode.Forbidden => "Bạn không có quyền tạo tệp mới trong thư mục này.",
                ErrorCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                _ => $"Lỗi lưu bản sao ({ex.Code}): {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            ActionErrorMessage = $"Không thể lưu bản sao mới: {ex.Message}";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task ExecuteReloadAsync()
    {
        if (_context == null || !CanConfirmReload) return;

        if (_service == null)
        {
            ActionErrorMessage = "Chưa cấu hình dịch vụ kết nối máy chủ (IConflictResolutionService).";
            return;
        }

        if (_context.OpenLocalDestination == null)
        {
            ActionErrorMessage = "Không có tệp đích cục bộ để ghi phiên bản mới nhất từ máy chủ.";
            return;
        }

        IsSubmitting = true;
        ActionErrorMessage = "";

        try
        {
            var ct = _operationCts?.Token ?? CancellationToken.None;
            var targetVersion = _serverVersion > 0 ? _serverVersion : 0;
            await _service.ReloadLatestAsync(_context.FilePath, targetVersion, _context.OpenLocalDestination, ct);

            CloseWithResult(new ConflictResolutionResult(
                ConflictResolutionChoice.ReloadLatest,
                ResolvedPath: _context.FilePath,
                NewVersion: _serverVersion > 0 ? _serverVersion : null));
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user closing dialog.
        }
        catch (NotSupportedException ex)
        {
            ActionErrorMessage = $"Backend/Client hiện tại chưa hỗ trợ tải xuống phiên bản mới: {ex.Message}";
        }
        catch (DfsException ex)
        {
            ActionErrorMessage = ex.Code switch
            {
                ErrorCode.NotFound => "Không tìm thấy tệp hoặc phiên bản trên máy chủ.",
                ErrorCode.Forbidden => "Bạn không có quyền đọc tệp này trên máy chủ.",
                ErrorCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                _ => $"Lỗi tải lại phiên bản mới ({ex.Code}): {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            ActionErrorMessage = $"Không thể tải lại bản mới nhất: {ex.Message}";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private void ExecuteCancel()
    {
        _operationCts?.Cancel();
        CloseWithResult(new ConflictResolutionResult(null));
    }

    private void CloseWithResult(ConflictResolutionResult result)
    {
        IsOpen = false;
        IsReloadConfirmationVisible = false;
        _pendingTcs?.TrySetResult(result);
        _pendingTcs = null;
    }

    private void ValidateCopyFileName()
    {
        var trimmed = CopyFileName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            CopyNameError = "Tên tệp mới không được để trống.";
            return;
        }

        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            CopyNameError = "Tên tệp không được chứa ký tự '/' hoặc '\\'.";
            return;
        }

        var originalName = _context != null ? Path.GetFileName(_context.FilePath) : "";
        if (!string.IsNullOrEmpty(originalName) && trimmed.Equals(originalName, StringComparison.OrdinalIgnoreCase))
        {
            CopyNameError = "Tên tệp mới phải khác tên tệp gốc.";
            return;
        }

        CopyNameError = "";
    }

    private void NotifyAllComparisonProperties()
    {
        OnPropertyChanged(nameof(BaseVersionText));
        OnPropertyChanged(nameof(BaseFetchedAtText));
        OnPropertyChanged(nameof(LocalSizeText));
        OnPropertyChanged(nameof(LocalModifiedAtText));
        OnPropertyChanged(nameof(LocalSha256Text));
        OnPropertyChanged(nameof(ServerVersionText));
        OnPropertyChanged(nameof(ServerAuthorText));
        OnPropertyChanged(nameof(ServerSizeText));
        OnPropertyChanged(nameof(ServerModifiedAtText));
        OnPropertyChanged(nameof(ServerSha256Text));
        OnPropertyChanged(nameof(HasSizeDifference));
        OnPropertyChanged(nameof(HasTimeDifference));
        OnPropertyChanged(nameof(ReloadWarningText));
    }

    private void RaiseCommandStates()
    {
        OnPropertyChanged(nameof(CanSaveAsCopy));
        OnPropertyChanged(nameof(CanRequestReload));
        OnPropertyChanged(nameof(CanConfirmReload));

        (ConfirmSaveAsCopyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (RequestReloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ConfirmReloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CancelReloadConfirmationCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private static string BuildDefaultCopyFileName(string originalFileName)
    {
        if (string.IsNullOrWhiteSpace(originalFileName))
        {
            return "file (copy 1)";
        }

        var stem = Path.GetFileNameWithoutExtension(originalFileName);
        var ext = Path.GetExtension(originalFileName);
        return $"{stem} (copy 1){ext}";
    }

    private static string GetParentDirectory(string dfsPath)
    {
        var lastSlash = dfsPath.LastIndexOf('/');
        if (lastSlash <= 0) return "/";
        return dfsPath[..lastSlash];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _operationCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation errors during disposal.
        }
        _operationCts?.Dispose();
        _operationCts = null;
        CloseWithResult(new ConflictResolutionResult(null));
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
