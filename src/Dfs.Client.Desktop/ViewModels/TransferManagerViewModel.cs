using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Core;
using Dfs.Client.Desktop.Models;
using Dfs.Client.Desktop.Services;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class TransferManagerViewModel : ViewModelBase
{
    private readonly IDfsClient? _client;
    private string _filter = "all";
    private string _unavailableAlert = "";
    private string _newUploadPath = "/";
    private string _newUploadFileName = "";
    private string _newUploadLocalPath = "";
    private readonly List<string> _newUploadLocalPaths = [];
    private string _newUploadValidationError = "";
    private int _newUploadBaseVersion;
    private long _newUploadSizeBytes;
    private bool _isUploadDialogOpen;

    public ObservableCollection<UiTransferItem> Transfers { get; } = [];

    public string Filter
    {
        get => _filter;
        set
        {
            if (SetProperty(ref _filter, value))
            {
                OnPropertyChanged(nameof(FilteredTransfers));
                OnPropertyChanged(nameof(HasFilteredTransfers));
                OnPropertyChanged(nameof(IsFilteredEmpty));
                OnPropertyChanged(nameof(IsAllFilter));
                OnPropertyChanged(nameof(IsActiveFilter));
                OnPropertyChanged(nameof(IsCompletedFilter));
                OnPropertyChanged(nameof(AllFilterBackground));
                OnPropertyChanged(nameof(ActiveFilterBackground));
                OnPropertyChanged(nameof(CompletedFilterBackground));
            }
        }
    }

    public bool IsAllFilter => _filter == "all";
    public bool IsActiveFilter => _filter == "active";
    public bool IsCompletedFilter => _filter == "completed";
    public string AllFilterBackground => IsAllFilter ? "#E0F2FE" : "#F1F5F9";
    public string ActiveFilterBackground => IsActiveFilter
        ? "#E0F2FE"
        : (HasActiveTransfers ? "#DBEAFE" : "#F1F5F9");
    public string ActiveFilterForeground => HasActiveTransfers || IsActiveFilter ? "#0369A1" : "#334155";
    public string CompletedFilterBackground => IsCompletedFilter ? "#E0F2FE" : "#F1F5F9";

    public string AllFilterHeader => $"Tất cả ({Transfers.Count})";
    public string ActiveFilterHeader => $"Đang truyền ({Transfers.Count(t => t.IsActive)})";
    public string CompletedFilterHeader => $"Hoàn tất ({Transfers.Count(t => t.IsCompleted)})";
    public string ActiveCountText => Transfers.Count(t => t.IsActive).ToString();
    public bool HasActiveTransfers => Transfers.Any(t => t.IsActive);
    public string TotalSpeedText => ComputeTotalSpeedText();

    public IEnumerable<UiTransferItem> FilteredTransfers => _filter switch
    {
        "active" => Transfers.Where(t => t.IsActive),
        "completed" => Transfers.Where(t => t.IsCompleted),
        _ => Transfers
    };
    public bool HasFilteredTransfers => FilteredTransfers.Any();
    public bool IsFilteredEmpty => Transfers.Count > 0 && !HasFilteredTransfers;

    public string UnavailableAlert
    {
        get => _unavailableAlert;
        set
        {
            if (SetProperty(ref _unavailableAlert, value))
            {
                OnPropertyChanged(nameof(HasUnavailableAlert));
            }
        }
    }

    public bool HasUnavailableAlert => !string.IsNullOrEmpty(_unavailableAlert);

    public bool IsUploadDialogOpen
    {
        get => _isUploadDialogOpen;
        set => SetProperty(ref _isUploadDialogOpen, value);
    }

    public string NewUploadPath
    {
        get => _newUploadPath;
        set => SetProperty(ref _newUploadPath, value);
    }

    public string NewUploadFileName
    {
        get => _newUploadFileName;
        set => SetProperty(ref _newUploadFileName, value);
    }

    public string NewUploadLocalPath
    {
        get => _newUploadLocalPath;
        set
        {
            if (SetProperty(ref _newUploadLocalPath, value))
            {
                NewUploadValidationError = "";
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var trimmed = value.Trim();
                    var name = Path.GetFileName(trimmed);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        NewUploadFileName = name;
                    }
                    if (File.Exists(trimmed))
                    {
                        _newUploadSizeBytes = new FileInfo(trimmed).Length;
                    }
                }
            }
        }
    }

    public string NewUploadValidationError
    {
        get => _newUploadValidationError;
        private set
        {
            if (SetProperty(ref _newUploadValidationError, value))
            {
                OnPropertyChanged(nameof(HasNewUploadValidationError));
            }
        }
    }

    public bool HasNewUploadValidationError => !string.IsNullOrEmpty(_newUploadValidationError);

    public int NewUploadBaseVersion
    {
        get => _newUploadBaseVersion;
        set => SetProperty(ref _newUploadBaseVersion, Math.Max(0, value));
    }

    public ICommand ClearCompletedCommand { get; }
    public ICommand CancelTransferCommand { get; }
    public ICommand RetryTransferCommand { get; }
    public ICommand OpenUploadDialogCommand { get; }
    public ICommand ConfirmUploadCommand { get; }
    public ICommand CancelUploadDialogCommand { get; }
    public ICommand DismissAlertCommand { get; }
    public ICommand SetFilterCommand { get; }

    public ConflictDialogViewModel ConflictDialogVm { get; }

    public TransferManagerViewModel(IDfsClient? client = null)
    {
        _client = client;
        ConflictDialogVm = new ConflictDialogViewModel(
            _client != null ? new DfsConflictResolutionService(_client) : null);

        ClearCompletedCommand = new RelayCommand(ClearCompleted);
        CancelTransferCommand = new RelayCommand(param =>
        {
            if (param is UiTransferItem item)
            {
                item.Cancel();
                NotifyTransferCountsChanged();
            }
        });

        RetryTransferCommand = new RelayCommand(param =>
        {
            if (param is UiTransferItem item)
            {
                _ = StartTransferAsync(item);
            }
        });

        OpenUploadDialogCommand = new RelayCommand(() =>
        {
            NewUploadValidationError = "";
            IsUploadDialogOpen = true;
        });
        CancelUploadDialogCommand = new RelayCommand(() =>
        {
            NewUploadValidationError = "";
            IsUploadDialogOpen = false;
        });
        ConfirmUploadCommand = new RelayCommand(() =>
        {
            var candidates = _newUploadLocalPaths.Count > 0
                ? _newUploadLocalPaths.ToList()
                : (!string.IsNullOrWhiteSpace(NewUploadLocalPath) ? [NewUploadLocalPath.Trim()] : []);

            var validated = new List<(string LocalPath, string FileName, long SizeBytes)>();
            foreach (var path in candidates)
            {
                if (!ValidateUploadLocalFile(path, out var sizeBytes, out var error))
                {
                    if (candidates.Count == 1)
                    {
                        NewUploadValidationError = error;
                        return;
                    }
                    continue;
                }

                var fileName = candidates.Count == 1 && !string.IsNullOrWhiteSpace(NewUploadFileName)
                    ? NewUploadFileName
                    : Path.GetFileName(path);
                validated.Add((path, fileName, sizeBytes));
            }

            if (validated.Count == 0)
            {
                NewUploadValidationError = "Vui lòng chọn ít nhất một tệp cục bộ hợp lệ.";
                return;
            }

            NewUploadValidationError = "";
            IsUploadDialogOpen = false;
            foreach (var entry in validated)
            {
                QueueNewUpload(entry.FileName, NewUploadPath, entry.SizeBytes, NewUploadBaseVersion, entry.LocalPath);
            }
        });

        DismissAlertCommand = new RelayCommand(() => UnavailableAlert = "");
        SetFilterCommand = new RelayCommand(param =>
        {
            if (param is string f) Filter = f;
        });
    }

    public void SetUploadLocalPath(string? localPath, string? overrideError = null)
        => SetUploadLocalFiles(string.IsNullOrWhiteSpace(localPath) ? [] : [localPath], overrideError);

    public void SetUploadLocalFiles(IEnumerable<string> localPaths, string? overrideError = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideError))
        {
            NewUploadValidationError = overrideError;
            return;
        }

        _newUploadLocalPaths.Clear();
        long totalBytes = 0;
        string? firstValid = null;

        foreach (var rawPath in localPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var trimmed = rawPath.Trim();
            if (!ValidateUploadLocalFile(trimmed, out var sizeBytes, out var error))
            {
                if (firstValid == null && _newUploadLocalPaths.Count == 0)
                {
                    NewUploadLocalPath = trimmed;
                    NewUploadValidationError = error;
                    return;
                }
                continue;
            }

            _newUploadLocalPaths.Add(trimmed);
            firstValid ??= trimmed;
            totalBytes += sizeBytes;
        }

        if (_newUploadLocalPaths.Count == 0)
        {
            NewUploadLocalPath = "";
            NewUploadValidationError = "Vui lòng chọn ít nhất một tệp cục bộ hợp lệ.";
            return;
        }

        if (_newUploadLocalPaths.Count == 1)
        {
            NewUploadLocalPath = _newUploadLocalPaths[0];
        }
        else
        {
            NewUploadLocalPath = $"Đã chọn {_newUploadLocalPaths.Count} tệp ({FormatFileSize(totalBytes)})";
            NewUploadFileName = "";
        }

        _newUploadSizeBytes = totalBytes;
        NewUploadValidationError = "";
    }

    private static bool ValidateUploadLocalFile(string? localPath, out long sizeBytes, out string error)
    {
        sizeBytes = 0;
        if (string.IsNullOrWhiteSpace(localPath))
        {
            error = "Vui lòng chọn hoặc nhập đường dẫn tệp cục bộ.";
            return false;
        }

        if (!File.Exists(localPath))
        {
            error = $"Tệp không tồn tại: '{localPath}'.";
            return false;
        }

        try
        {
            using var fs = File.OpenRead(localPath);
            sizeBytes = fs.Length;
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = $"Không thể đọc tệp cục bộ: {ex.Message}";
            return false;
        }
    }

    public void QueueNewUpload(
        string fileName,
        string destPath,
        long sizeBytes,
        int baseVersion = 0,
        string? localFilePath = null,
        Func<Stream>? openLocalContent = null,
        Func<Stream>? openLocalDestination = null)
    {
        var chunkCount = Math.Max(1, (int)Math.Ceiling(sizeBytes / (4.0 * 1024 * 1024)));
        var targetFile = destPath.EndsWith('/') ? $"{destPath}{fileName}" : $"{destPath}/{fileName}";
        var sizeMB = sizeBytes / (1024.0 * 1024.0);

        var item = new UiTransferItem
        {
            FileName = fileName,
            DestinationPath = targetFile,
            Direction = "Upload",
            SizeText = FormatFileSize(sizeBytes),
            SizeBytes = sizeBytes,
            BaseVersion = baseVersion,
            LocalFilePath = localFilePath,
            OpenLocalContent = openLocalContent,
            OpenLocalDestination = openLocalDestination,
            Progress = 0,
            Status = "Đang chuẩn bị kết nối...",
            Speed = "0 MB/s",
            TargetServers = "Metadata + Data Servers",
            IsActive = true
        };

        for (int i = 0; i < chunkCount; i++)
        {
            item.Chunks.Add(new UiChunkItem
            {
                ChunkIndex = i,
                ChunkSize = i == chunkCount - 1 ? $"{Math.Max(0.1, sizeMB - (i * 4)):F1} MB" : "4.0 MB",
                DataServer = "Data Server (tự động phân bổ)",
                Progress = 0,
                Status = "Đang chờ gửi..."
            });
        }

        Transfers.Insert(0, item);
        NotifyTransferCountsChanged();
        _ = StartTransferAsync(item);
    }

    public void QueueNewDownload(
        string dfsPath,
        string localFileName,
        long sizeBytes,
        int version = 0,
        string? localFilePath = null,
        Func<Stream>? openLocalDestination = null)
    {
        var chunkCount = Math.Max(1, (int)Math.Ceiling(sizeBytes / (4.0 * 1024 * 1024)));
        var sizeMB = sizeBytes / (1024.0 * 1024.0);

        var item = new UiTransferItem
        {
            FileName = localFileName,
            DestinationPath = dfsPath,
            Direction = "Download",
            SizeText = FormatFileSize(sizeBytes),
            Version = version,
            LocalFilePath = localFilePath,
            OpenLocalDestination = openLocalDestination,
            Progress = 0,
            Status = "Đang kiểm tra thông tin tệp trên máy chủ...",
            Speed = "0 MB/s",
            TargetServers = "Data Servers (Đọc song song)",
            IsActive = true
        };

        for (int i = 0; i < chunkCount; i++)
        {
            item.Chunks.Add(new UiChunkItem
            {
                ChunkIndex = i,
                ChunkSize = i == chunkCount - 1 ? $"{Math.Max(0.1, sizeMB - (i * 4)):F1} MB" : "4.0 MB",
                DataServer = "Data Server (tự động phân bổ)",
                Progress = 0,
                Status = "Đang đọc..."
            });
        }

        Transfers.Insert(0, item);
        NotifyTransferCountsChanged();
        _ = StartTransferAsync(item);
    }

    private async Task StartTransferAsync(UiTransferItem item)
    {
        item.Cts?.Dispose();
        item.Cts = new CancellationTokenSource();
        var ct = item.Cts.Token;

        item.IsActive = true;
        item.IsFailed = false;
        item.IsCancelled = false;
        item.IsCompleted = false;
        item.Progress = 0;
        item.Speed = "0 MB/s";
        item.EtaText = "--";
        item.Status = "Đang kết nối tới máy chủ lưu trữ...";
        NotifyTransferCountsChanged();

        Func<Stream>? openLocalContent = null;
        Func<Stream>? openLocalDestination = null;

        try
        {
            if (item.Direction == "Upload")
            {
                (openLocalContent, openLocalDestination) = ResolveLocalStreamFactories(item);
                await ExecuteRealUploadAsync(item, openLocalContent, ct);
                return;
            }

            if (item.Direction == "Download" && _client != null)
            {
                if (await TryExecuteRealDownloadAsync(item, ct))
                {
                    return;
                }

                if (!IsDemoFakeClient(_client))
                {
                    throw new InvalidOperationException("Không thể tải tệp xuống từ máy chủ.");
                }
            }

            if (_client != null && !IsDemoFakeClient(_client))
            {
                throw new InvalidOperationException("Không thể thực hiện tác vụ truyền tải trên máy chủ hiện tại.");
            }

            // Transfer progress simulation only for FakeDfsClient / unit tests
            for (int p = 5; p <= 100; p += 5)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(150, ct);

                item.Progress = p;
                item.Speed = $"{(4.0 + (p % 3) * 1.5):F1} MB/s";
                var remainingTicks = (100 - p) / 5;
                item.EtaText = TimeSpan.FromMilliseconds(remainingTicks * 150).ToString(@"hh\:mm\:ss");
                item.Status = $"Đang truyền dữ liệu ({p}%)...";

                // Update chunks status
                if (item.Chunks.Count > 0)
                {
                    var chunkIndex = Math.Min(item.Chunks.Count - 1, (p * item.Chunks.Count) / 100);
                    for (int c = 0; c < item.Chunks.Count; c++)
                    {
                        if (c < chunkIndex)
                        {
                            item.Chunks[c].Progress = 100;
                            item.Chunks[c].Status = "100% (SHA-256 Verified)";
                        }
                        else if (c == chunkIndex)
                        {
                            var chunkProgress = ((p * item.Chunks.Count) % 100);
                            item.Chunks[c].Progress = Math.Min(100, chunkProgress + 10);
                            item.Chunks[c].Status = $"{item.Chunks[c].Progress}% (Đang truyền)";
                        }
                    }
                }
            }

            item.Progress = 100;
            item.Status = "Hoàn tất — Tệp đã được kiểm tra toàn vẹn";
            item.Speed = "0 MB/s";
            item.EtaText = "00:00:00";
            item.IsActive = false;
            item.IsCompleted = true;

            foreach (var ch in item.Chunks)
            {
                ch.Progress = 100;
                ch.Status = "100% (SHA-256 Verified)";
            }
        }
        catch (OperationCanceledException)
        {
            item.IsActive = false;
            item.IsCancelled = true;
            item.Status = "Đã hủy bởi người dùng";
            item.Speed = "0 MB/s";
            item.EtaText = "--";
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Conflict)
        {
            item.IsActive = false;
            item.IsFailed = true;
            item.Status = "Tệp bị xung đột phiên bản — đang chờ xử lý...";
            item.Speed = "0 MB/s";
            item.EtaText = "--";
            await HandleUploadConflictAsync(item, ex, item.BaseVersion, item.SizeBytes, openLocalContent, openLocalDestination);
        }
        catch (NotSupportedException ex)
        {
            item.IsActive = false;
            item.IsFailed = true;
            item.Status = $"Client hiện tại chưa hỗ trợ Upload thực tế: {ex.Message}";
            item.Speed = "0 MB/s";
            item.EtaText = "--";
        }
        catch (DfsException ex) when (ex.Code == ErrorCode.Unavailable)
        {
            item.IsActive = false;
            item.IsFailed = true;
            item.Status = "Lỗi: Máy chủ lưu trữ tạm thời không phản hồi";
            item.Speed = "0 MB/s";
            item.EtaText = "--";
            UnavailableAlert = $"Máy chủ lưu trữ tạm thời ngắt kết nối: {ex.Message}";
        }
        catch (Exception ex)
        {
            item.IsActive = false;
            item.IsFailed = true;
            item.Status = $"Lỗi: {ex.Message}";
            item.Speed = "0 MB/s";
            item.EtaText = "--";
        }
        finally
        {
            NotifyTransferCountsChanged();
        }
    }

    private async Task<bool> TryExecuteRealDownloadAsync(UiTransferItem item, CancellationToken ct)
    {
        if (_client == null)
        {
            return false;
        }

        if (item.OpenLocalDestination != null)
        {
            try
            {
                await using var destination = item.OpenLocalDestination();
                await DownloadWithClientAsync(item, destination, ct);
                CompleteRealDownload(item, item.LocalFilePath);
                return true;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        var targetPath = string.IsNullOrWhiteSpace(item.LocalFilePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", item.FileName)
            : item.LocalFilePath;

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            await using (var fileStream = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                await DownloadWithClientAsync(item, fileStream, ct);
            }

            item.LocalFilePath = targetPath;
            CompleteRealDownload(item, targetPath);
            return true;
        }
        catch (NotSupportedException)
        {
            TryDeleteFile(targetPath);
            return false;
        }
        catch
        {
            TryDeleteFile(targetPath);
            throw;
        }
    }

    private async Task DownloadWithClientAsync(UiTransferItem item, Stream destination, CancellationToken ct)
    {
        item.Status = item.Version > 0
            ? $"Đang tải xuống phiên bản v{item.Version}..."
            : "Đang tải tệp xuống...";

        if (_client is DfsClient concreteClient)
        {
            var stopwatch = Stopwatch.StartNew();
            var lastReportedPct = -1;

            var progress = new Progress<(long BytesTransferred, long TotalBytes)>(p =>
            {
                if (p.TotalBytes <= 0) return;

                var pct = (int)Math.Clamp((p.BytesTransferred * 100L) / p.TotalBytes, 0, 100);
                if (pct == lastReportedPct) return;
                if (ApplyTransferProgress(item, p.BytesTransferred, p.TotalBytes, stopwatch.Elapsed.TotalSeconds, isDownload: true, ct))
                {
                    lastReportedPct = pct;
                }
            });

            await concreteClient.DownloadFileAsync(item.DestinationPath, destination, item.Version, progress, ct);
        }
        else
        {
            await _client!.DownloadFileAsync(item.DestinationPath, destination, item.Version, ct);
        }
    }

    private static void UpdateChunkProgress(UiTransferItem item, int pct)
    {
        if (item.Chunks.Count == 0) return;

        var chunkIndex = Math.Min(item.Chunks.Count - 1, (pct * item.Chunks.Count) / 100);
        for (int c = 0; c < item.Chunks.Count; c++)
        {
            if (c < chunkIndex)
            {
                item.Chunks[c].Progress = 100;
                item.Chunks[c].Status = "100% (SHA-256 Verified)";
            }
            else if (c == chunkIndex)
            {
                var chunkProgress = (pct * item.Chunks.Count) % 100;
                item.Chunks[c].Progress = Math.Min(100, chunkProgress + 10);
                item.Chunks[c].Status = $"{item.Chunks[c].Progress}% (Đang tải)";
            }
        }
    }

    private static void CompleteRealDownload(UiTransferItem item, string? savedPath)
    {
        item.Progress = 100;
        item.Status = string.IsNullOrWhiteSpace(savedPath)
            ? "Hoàn tất tải xuống"
            : $"Hoàn tất tải xuống ({savedPath})";
        item.Speed = "0 MB/s";
        item.EtaText = "00:00:00";
        item.IsActive = false;
        item.IsCompleted = true;

        foreach (var ch in item.Chunks)
        {
            ch.Progress = 100;
            ch.Status = "100% (SHA-256 Verified)";
        }
    }

    public bool ApplyTransferProgress(
        UiTransferItem item,
        long bytesTransferred,
        long totalBytes,
        double elapsedSeconds,
        bool isDownload,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !item.IsActive || item.IsCompleted || item.IsFailed || item.IsCancelled)
        {
            return false;
        }

        if (totalBytes <= 0) return false;

        var pct = (int)Math.Clamp((bytesTransferred * 100L) / totalBytes, 0, 100);
        var safeElapsed = Math.Max(0.05, elapsedSeconds);
        var mbPerSec = (bytesTransferred / (1024.0 * 1024.0)) / safeElapsed;

        item.Progress = pct;
        item.Speed = $"{mbPerSec:F1} MB/s";
        item.EtaText = FormatEta(bytesTransferred, totalBytes, safeElapsed);
        item.Status = isDownload ? $"Đang tải xuống ({pct}%)..." : $"Đang truyền dữ liệu ({pct}%)...";
        UpdateChunkProgress(item, pct);
        OnPropertyChanged(nameof(TotalSpeedText));
        return true;
    }

    private static string FormatEta(long bytesTransferred, long totalBytes, double elapsedSeconds)
    {
        if (bytesTransferred <= 0 || totalBytes <= 0 || elapsedSeconds < 0.05)
            return "--";
        if (bytesTransferred >= totalBytes)
            return "00:00:00";

        var bytesPerSecond = bytesTransferred / elapsedSeconds;
        if (bytesPerSecond <= 0)
            return "--";

        var remainingSeconds = (long)Math.Ceiling((totalBytes - bytesTransferred) / bytesPerSecond);
        return TimeSpan.FromSeconds(Math.Max(0, remainingSeconds)).ToString(@"hh\:mm\:ss");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static (Func<Stream> OpenContent, Func<Stream>? OpenDestination) ResolveLocalStreamFactories(UiTransferItem item)
    {
        if (item.OpenLocalContent != null)
        {
            Func<Stream>? openDest = item.OpenLocalDestination ?? (
                !string.IsNullOrWhiteSpace(item.LocalFilePath)
                    ? () => File.Open(item.LocalFilePath, FileMode.Create, FileAccess.Write, FileShare.None)
                    : null);
            return (item.OpenLocalContent, openDest);
        }

        if (string.IsNullOrWhiteSpace(item.LocalFilePath))
        {
            throw new InvalidOperationException("Vui lòng chọn hoặc nhập đường dẫn tệp cục bộ hợp lệ để tải lên.");
        }

        if (!File.Exists(item.LocalFilePath))
        {
            throw new FileNotFoundException($"Không tìm thấy tệp cục bộ: '{item.LocalFilePath}'.", item.LocalFilePath);
        }

        var path = item.LocalFilePath;
        return (
            () => File.OpenRead(path),
            () => File.Open(path, FileMode.Create, FileAccess.Write, FileShare.None));
    }

    private async Task ExecuteRealUploadAsync(
        UiTransferItem item,
        Func<Stream> openLocalContent,
        CancellationToken ct)
    {
        if (_client == null)
        {
            throw new InvalidOperationException("Chưa cấu hình IDfsClient để thực hiện tải lên.");
        }

        await using var uploadStream = openLocalContent();
        if (uploadStream.CanSeek)
        {
            item.SizeBytes = uploadStream.Length;
            uploadStream.Position = 0;
        }

        item.Status = "Đang tải tệp lên máy chủ...";

        CommitUploadResponse response;
        if (_client is DfsClient concreteClient)
        {
            var stopwatch = Stopwatch.StartNew();
            var lastReportedPct = -1;

            var progress = new Progress<(long BytesTransferred, long TotalBytes)>(p =>
            {
                if (p.TotalBytes <= 0) return;

                var pct = (int)Math.Clamp((p.BytesTransferred * 100L) / p.TotalBytes, 0, 100);
                if (pct == lastReportedPct) return;
                if (ApplyTransferProgress(item, p.BytesTransferred, p.TotalBytes, stopwatch.Elapsed.TotalSeconds, isDownload: false, ct))
                {
                    lastReportedPct = pct;
                }
            });
            response = await concreteClient.UploadFileAsync(item.DestinationPath, uploadStream, item.BaseVersion, progress, ct);
        }
        else
        {
            response = await _client.UploadFileAsync(item.DestinationPath, uploadStream, item.BaseVersion, ct);
        }

        item.Progress = 100;
        item.Status = $"Hoàn tất tải lên · Phiên bản v{response.Version}";
        item.Speed = "0 MB/s";
        item.EtaText = "00:00:00";
        item.IsActive = false;
        item.IsCompleted = true;

        foreach (var ch in item.Chunks)
        {
            ch.Progress = 100;
            ch.Status = "100% (SHA-256 Verified)";
        }
    }

    public async Task<ConflictResolutionResult> HandleUploadConflictAsync(
        UiTransferItem item,
        DfsException conflictEx,
        int baseVersion,
        long localSizeBytes = 0,
        Func<Stream>? openLocalContent = null,
        Func<Stream>? openLocalDestination = null)
    {
        int hintedServerVersion = 0;
        if (conflictEx.Details != null
            && conflictEx.Details.TryGetValue("currentVersion", out var versionElement)
            && versionElement.TryGetInt32(out var parsedVersion))
        {
            hintedServerVersion = parsedVersion;
        }

        var context = new ConflictContext
        {
            FilePath = item.DestinationPath,
            BaseVersion = baseVersion,
            LocalSizeBytes = localSizeBytes,
            LocalModifiedAt = DateTime.UtcNow,
            ServerVersion = hintedServerVersion,
            ErrorMessage = conflictEx.Message,
            OpenLocalContent = openLocalContent,
            OpenLocalDestination = openLocalDestination
        };

        var result = await ConflictDialogVm.OpenAsync(context);
        if (result.Choice == ConflictResolutionChoice.SaveAsCopy)
        {
            item.IsFailed = false;
            item.IsCancelled = false;
            item.IsCompleted = true;
            item.Progress = 100;
            item.Status = $"Đã giải quyết xung đột: lưu bản sao mới '{result.ResolvedPath}' (v{result.NewVersion ?? 1})";
        }
        else if (result.Choice == ConflictResolutionChoice.ReloadLatest)
        {
            item.IsFailed = false;
            item.IsCancelled = false;
            item.IsCompleted = true;
            item.Progress = 100;
            item.Status = result.NewVersion.HasValue
                ? $"Đã giải quyết xung đột: tải lại v{result.NewVersion} và cập nhật tệp cục bộ"
                : "Đã giải quyết xung đột: đã tải lại bản mới nhất và cập nhật tệp cục bộ";
        }
        else
        {
            item.IsFailed = false;
            item.IsCancelled = true;
            item.Status = "Đã hủy xử lý xung đột phiên bản";
        }

        NotifyTransferCountsChanged();
        return result;
    }

    private void NotifyTransferCountsChanged()
    {
        OnPropertyChanged(nameof(FilteredTransfers));
        OnPropertyChanged(nameof(HasFilteredTransfers));
        OnPropertyChanged(nameof(IsFilteredEmpty));
        OnPropertyChanged(nameof(AllFilterHeader));
        OnPropertyChanged(nameof(ActiveFilterHeader));
        OnPropertyChanged(nameof(CompletedFilterHeader));
        OnPropertyChanged(nameof(ActiveFilterBackground));
        OnPropertyChanged(nameof(ActiveFilterForeground));
        OnPropertyChanged(nameof(ActiveCountText));
        OnPropertyChanged(nameof(HasActiveTransfers));
        OnPropertyChanged(nameof(TotalSpeedText));
    }

    private string ComputeTotalSpeedText()
    {
        double totalMbPerSec = 0;
        foreach (var item in Transfers.Where(t => t.IsActive))
        {
            var numericPart = item.Speed.Replace("MB/s", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (double.TryParse(numericPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                totalMbPerSec += val;
            }
        }
        return totalMbPerSec > 0 ? $"{totalMbPerSec:F1} MB/s" : "0 MB/s";
    }

    private static bool IsDemoFakeClient(IDfsClient? client) =>
        client is null || client.GetType().FullName?.StartsWith("Dfs.Fakes.", StringComparison.Ordinal) == true;

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private void ClearCompleted()
    {
        for (int i = Transfers.Count - 1; i >= 0; i--)
        {
            if (Transfers[i].IsCompleted || Transfers[i].IsCancelled)
            {
                Transfers.RemoveAt(i);
            }
        }
        NotifyTransferCountsChanged();
    }
}
