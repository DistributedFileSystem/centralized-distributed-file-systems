using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public sealed class UiDirectoryNode : INotifyPropertyChanged
{
    private bool _isExpanded = true;
    private bool _isSelected;

    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "/";
    public ObservableCollection<UiDirectoryNode> Children { get; } = [];

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UiDirectoryNode(string name, string fullPath)
    {
        Name = name;
        FullPath = fullPath;
    }
}

public sealed class UiBreadcrumbItem
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "/";
    public bool IsLast { get; set; }

    public UiBreadcrumbItem(string name, string fullPath, bool isLast = false)
    {
        Name = name;
        FullPath = fullPath;
        IsLast = isLast;
    }
}

public sealed class UiFileItem
{
    private readonly string? _ownerDisplayOverride;

    public ItemInfo Raw { get; }
    public bool ShowAdminInspectOptions { get; }
    public bool ShowAdminFileInspectMenu => ShowAdminInspectOptions && !IsFolder;
    public string Name => Raw.Name;
    public string Path => Raw.Path;
    public bool IsFolder => Raw.Kind == ItemKind.Folder;
    public string NameFontWeight => IsFolder ? "SemiBold" : "Normal";

    public string IconGlyph
    {
        get
        {
            if (IsFolder) return "📁";
            var ext = System.IO.Path.GetExtension(Name).ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "📕",
                ".txt" or ".md" or ".doc" or ".docx" => "📄",
                ".cs" or ".json" or ".xml" or ".yml" or ".yaml" or ".axaml" => "📜",
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" => "🖼️",
                ".zip" or ".rar" or ".tar" or ".gz" or ".7z" => "📦",
                ".bin" or ".dat" or ".sqlite" or ".db" => "🗃️",
                _ => "📄"
            };
        }
    }

    public string SizeString => IsFolder ? "-" : FormatBytes(Raw.Size);
    public string VersionString => IsFolder ? "-" : $"v{Raw.CurrentVersion}";
    public string OwnerString => _ownerDisplayOverride ?? (!string.IsNullOrWhiteSpace(Raw.OwnerUsername) ? Raw.OwnerUsername : Raw.OwnerId);
    public string ModifiedString => Raw.ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public UiFileItem(ItemInfo raw, string? ownerDisplayOverride = null, bool showAdminInspectOptions = true)
    {
        Raw = raw;
        _ownerDisplayOverride = string.IsNullOrWhiteSpace(ownerDisplayOverride) ? null : ownerDisplayOverride;
        ShowAdminInspectOptions = showAdminInspectOptions;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}

public sealed record UiShareTargetOption(SubjectType SubjectType, string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record UiShareRoleOption(string RoleId, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record UiShareGrantItem(string GrantId, string SubjectDisplay, string RoleDisplay, bool CanRevoke);

public sealed class UiChunkItem : INotifyPropertyChanged
{
    private int _progress;
    private string _status = "Chờ truyền";

    public int ChunkIndex { get; set; }
    public string ChunkId { get; set; } = "";
    public string ChunkSize { get; set; } = "4.0 MB";
    public string DataServer { get; set; } = "";
    public string Sha256 { get; set; } = "";

    public int Progress
    {
        get => _progress;
        set
        {
            if (_progress != value)
            {
                _progress = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Progress)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FormattedProgress)));
            }
        }
    }

    public string Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
        }
    }

    public string FormattedProgress => $"{Progress}%";
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class UiTransferItem : INotifyPropertyChanged
{
    private int _progress;
    private string _status = "Khởi tạo";
    private string _speed = "0.0 MB/s";
    private string _etaText = "--";
    private bool _isActive = true;
    private bool _isCompleted;
    private bool _isFailed;
    private bool _isCancelled;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string FileName { get; set; } = "";
    public string DestinationPath { get; set; } = "/";
    public string Direction { get; set; } = "Upload";
    public string TargetServers { get; set; } = "127.0.0.1:7001";
    public string SizeText { get; set; } = "0 B";
    public long SizeBytes { get; set; }
    public int BaseVersion { get; set; }
    public int Version { get; set; }
    public string? LocalFilePath { get; set; }
    public Func<System.IO.Stream>? OpenLocalContent { get; set; }
    public Func<System.IO.Stream>? OpenLocalDestination { get; set; }
    public ObservableCollection<UiChunkItem> Chunks { get; } = [];

    public System.Threading.CancellationTokenSource? Cts { get; set; }

    public int Progress
    {
        get => _progress;
        set
        {
            if (_progress != value)
            {
                _progress = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Progress)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FormattedProgress)));
            }
        }
    }

    public string Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
        }
    }

    public string Speed
    {
        get => _speed;
        set
        {
            if (_speed != value)
            {
                _speed = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Speed)));
            }
        }
    }

    public string EtaText
    {
        get => _etaText;
        set
        {
            if (_etaText != value)
            {
                _etaText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EtaText)));
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanCancel)));
            }
        }
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set
        {
            if (_isCompleted != value)
            {
                _isCompleted = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompleted)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressBarColor)));
            }
        }
    }

    public bool IsFailed
    {
        get => _isFailed;
        set
        {
            if (_isFailed != value)
            {
                _isFailed = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFailed)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanRetry)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressBarColor)));
            }
        }
    }

    public bool IsCancelled
    {
        get => _isCancelled;
        set
        {
            if (_isCancelled != value)
            {
                _isCancelled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCancelled)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanRetry)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressBarColor)));
            }
        }
    }

    public bool CanCancel => IsActive;
    public bool CanRetry => IsFailed || IsCancelled;

    public string FormattedProgress => $"{Progress}%";

    public string ProgressBarColor =>
        IsCompleted ? "#28A745" :
        IsFailed ? "#DC3545" :
        IsCancelled ? "#6C757D" : "#0066CC";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Cancel()
    {
        if (!IsActive) return;
        Cts?.Cancel();
        IsActive = false;
        IsCancelled = true;
        Status = "Đã hủy bởi người dùng";
        Speed = "0 MB/s";
        EtaText = "--";
    }
}

public sealed record UiAdminOption(string Id, string DisplayLabel)
{
    public override string ToString() => DisplayLabel;
}

public sealed class UiUserItem : INotifyPropertyChanged
{
    private bool _disabled;
    private string _groupsText = "";

    public string Id { get; }
    public string Username { get; }

    public bool Disabled
    {
        get => _disabled;
        set
        {
            if (_disabled != value)
            {
                _disabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Disabled)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusColor)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBadgeBackground)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleActionText)));
            }
        }
    }

    public string StatusText => Disabled ? "Đã khóa" : "Hoạt động";
    public string StatusColor => Disabled ? "#DC3545" : "#28A745";
    public string StatusBadgeBackground => Disabled ? "#FEE2E2" : "#DCFCE7";
    public string ToggleActionText => Disabled ? "Mở khóa" : "Khóa tài khoản";

    public string GroupsText
    {
        get => _groupsText;
        set
        {
            if (_groupsText != value)
            {
                _groupsText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GroupsText)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public long UsedBytes { get; }
    public long QuotaLimitBytes { get; }
    public bool HasQuota => QuotaLimitBytes > 0;
    public double UsagePercent => QuotaLimitBytes > 0
        ? Math.Clamp((double)UsedBytes / QuotaLimitBytes * 100.0, 0.0, 100.0)
        : 0.0;
    public string QuotaUsageText => HasQuota
        ? $"{FormatQuotaBytes(UsedBytes)} / {FormatQuotaBytes(QuotaLimitBytes)}"
        : "Hệ thống";
    public string QuotaPercentText => HasQuota ? $"{UsagePercent:0.#}%" : "";
    public string QuotaBarBrush => UsagePercent >= 90
        ? "#DC2626"
        : UsagePercent >= 75
            ? "#D97706"
            : "#0284C7";

    public UiUserItem(UserInfo raw)
    {
        Id = raw.Id;
        Username = raw.Username;
        GroupIds = [.. raw.GroupIds];
        _disabled = raw.Disabled;
        _groupsText = raw.GroupIds.Count > 0 ? string.Join(", ", raw.GroupIds) : "Không có";
        UsedBytes = raw.UsedBytes;
        QuotaLimitBytes = raw.QuotaLimitBytes;
    }

    public UiUserItem(string id, string username, bool disabled, string groups, long usedBytes = 0, long quotaLimitBytes = 0)
    {
        Id = id;
        Username = username;
        GroupIds = [];
        _disabled = disabled;
        _groupsText = groups;
        UsedBytes = usedBytes;
        QuotaLimitBytes = quotaLimitBytes;
    }

    public System.Collections.Generic.List<string> GroupIds { get; }
    public string DisplayLabel => $"{Username} ({Id})";

    private static string FormatQuotaBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        int idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return idx == 0 ? $"{value:0} {units[idx]}" : $"{value:0.##} {units[idx]}";
    }
}

public sealed class UiGroupItem : INotifyPropertyChanged
{
    public string? OrganizationId { get; }
    private string _name = "";
    private string _memberCountText = "";

    public string Id { get; }
    public string DisplayLabel => $"{Name} ({Id})";
    public ObservableCollection<string> Members { get; } = [];
    public ObservableCollection<UiAdminOption> MemberItems { get; } = [];

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayLabel)));
            }
        }
    }

    public string MemberCountText
    {
        get => _memberCountText;
        set
        {
            if (_memberCountText != value)
            {
                _memberCountText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MemberCountText)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UiGroupItem(GroupInfo raw)
    {
        Id = raw.Id;
        OrganizationId = raw.OrganizationId;
        _name = raw.Name;
        foreach (var m in raw.MemberIds) Members.Add(m);
        _memberCountText = $"{Members.Count} thành viên";
        SyncMemberItems();
    }

    public UiGroupItem(string id, string name, int count)
    {
        Id = id;
        _name = name;
        _memberCountText = $"{count} thành viên";
    }

    public void SyncMemberItems(System.Collections.Generic.IReadOnlyDictionary<string, string>? userNamesById = null)
    {
        MemberItems.Clear();
        foreach (var memberId in Members)
        {
            var label = userNamesById != null && userNamesById.TryGetValue(memberId, out var username)
                ? $"{username} ({memberId})"
                : memberId;
            MemberItems.Add(new UiAdminOption(memberId, label));
        }
        MemberCountText = $"{Members.Count} thành viên";
    }
}

public sealed class UiGrantItem
{
    public string Id { get; }
    public string RoleId { get; }
    public string RoleDisplay { get; }
    public SubjectType? SubjectType { get; }
    public string? SubjectId { get; }
    public string Subject { get; }
    public string SubjectDisplay { get; }
    public string TargetPath { get; }
    public string InheritText { get; }
    public string SourceText { get; }
    public bool IsProtected { get; init; }
    public bool CanRevoke => !IsProtected && !SourceText.StartsWith("Kế thừa", StringComparison.OrdinalIgnoreCase);

    public bool IsGroupGrant => SubjectType == Dfs.Shared.Messages.SubjectType.Group
        || Subject.StartsWith("Group:", StringComparison.OrdinalIgnoreCase);
    public string SubjectTypeLabel => IsGroupGrant ? "Nhóm" : "Người dùng";
    public string SubjectTypeBadgeBackground => IsGroupGrant ? "#EDE9FE" : "#E0F2FE";
    public string SubjectTypeBadgeForeground => IsGroupGrant ? "#6D28D9" : "#0369A1";
    public string SubjectCleanName
    {
        get
        {
            var text = SubjectDisplay;
            if (text.StartsWith("User:", StringComparison.OrdinalIgnoreCase)) text = text[5..].Trim();
            else if (text.StartsWith("Group:", StringComparison.OrdinalIgnoreCase)) text = text[6..].Trim();
            var parenIdx = text.LastIndexOf(" (", StringComparison.Ordinal);
            if (parenIdx > 0 && text.EndsWith(")", StringComparison.Ordinal))
            {
                text = text[..parenIdx].Trim();
            }
            return text;
        }
    }

    public bool IsSystemScope => string.IsNullOrWhiteSpace(TargetPath)
        || TargetPath.Contains("Hệ thống", StringComparison.OrdinalIgnoreCase);
    public string TargetDisplay => IsSystemScope ? "Toàn hệ thống" : TargetPath;

    public string RoleBadgeBackground => RoleDisplay.ToLowerInvariant() switch
    {
        "admin" => "#F3E8FF",
        "auditor" => "#FEF3C7",
        "owner" => "#DCFCE7",
        "editor" => "#DBEAFE",
        _ => "#F1F5F9"
    };

    public string RoleBadgeForeground => RoleDisplay.ToLowerInvariant() switch
    {
        "admin" => "#7C3AED",
        "auditor" => "#B45309",
        "owner" => "#15803D",
        "editor" => "#0369A1",
        _ => "#475569"
    };

    public UiGrantItem(GrantInfo raw, string? roleName = null, string? subjectDisplayName = null)
    {
        Id = raw.Id;
        RoleId = raw.RoleId;
        RoleDisplay = string.IsNullOrWhiteSpace(roleName) ? raw.RoleId : roleName;
        SubjectType = raw.SubjectType;
        SubjectId = raw.SubjectId;
        Subject = $"{raw.SubjectType}: {raw.SubjectId}";
        SubjectDisplay = string.IsNullOrWhiteSpace(subjectDisplayName)
            ? Subject
            : $"{raw.SubjectType}: {subjectDisplayName}";
        TargetPath = raw.Path ?? "(Hệ thống toàn cục)";
        InheritText = "Kế thừa";
        SourceText = raw.Path != null ? "Trực tiếp" : "Toàn cục";
    }

    public UiGrantItem(string id, string roleId, string subject, string path, bool inherit, string source = "Trực tiếp")
    {
        Id = id;
        RoleId = roleId;
        RoleDisplay = roleId;
        Subject = subject;
        SubjectDisplay = subject;
        TargetPath = path;
        InheritText = inherit ? "Có" : "Không";
        SourceText = source;
    }
}

public sealed class UiVersionItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public int Version { get; }
    public long Size { get; }
    public string CreatedBy { get; }
    public DateTime CreatedAt { get; }
    public int ChunkCount { get; }
    public bool IsCurrent { get; }

    public string VersionLabel => IsCurrent ? $"v{Version} (Mới nhất)" : $"v{Version}";
    public string BadgeBackground => IsCurrent ? "#DCFCE7" : "#F1F5F9";
    public string BadgeForeground => IsCurrent ? "#166534" : "#475569";
    public string FormattedSize => FormatBytes(Size);
    public string FormattedCreatedAt => CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public string ActionText => IsCurrent ? "Đang xem" : "Tải về";
    public bool CanDownload => !IsCurrent;
    public string ChunkCountText => $"{ChunkCount} chunks";

    public ObservableCollection<UiChunkItem> Chunks { get; } = [];

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UiVersionItem(VersionInfo raw, bool isCurrent = false)
    {
        Version = raw.Version;
        Size = raw.Size;
        CreatedBy = raw.CreatedBy;
        CreatedAt = raw.CreatedAt;
        ChunkCount = raw.ChunkCount;
        IsCurrent = isCurrent;
    }

    public UiVersionItem(int version, long size, string createdBy, DateTime createdAt, int chunkCount, bool isCurrent = false)
    {
        Version = version;
        Size = size;
        CreatedBy = createdBy;
        CreatedAt = createdAt;
        ChunkCount = chunkCount;
        IsCurrent = isCurrent;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}

public sealed class UiDataServerItem
{
    public DataServerInfo Raw { get; }

    public string NodeId => Raw.NodeId;
    public string Address => Raw.Address;
    public DataServerStatus Status => Raw.Status;
    public bool IsAlive => Raw.Status == DataServerStatus.Alive;
    public bool IsDead => !IsAlive;

    public string StatusText => IsAlive ? "ALIVE" : "DEAD";
    public string StatusBadgeBackground => IsAlive ? "#DCFCE7" : "#FEE2E2";
    public string StatusBadgeForeground => IsAlive ? "#166534" : "#991B1B";

    public long CapacityBytes => Math.Max(0, Raw.CapacityBytes);
    public long FreeBytes => CapacityBytes > 0 ? Math.Clamp(Raw.FreeBytes, 0, CapacityBytes) : Math.Max(0, Raw.FreeBytes);
    public long UsedBytes => CapacityBytes > 0 ? Math.Max(0, CapacityBytes - FreeBytes) : 0;
    public double UsagePercent => CapacityBytes > 0 ? Math.Clamp(UsedBytes * 100.0 / CapacityBytes, 0.0, 100.0) : 0.0;

    public string UsagePercentText => CapacityBytes > 0 ? $"{UsagePercent:F1}%" : "--";
    public string UsageBarColor => UsagePercent >= 90.0 ? "#DC2626" : UsagePercent >= 80.0 ? "#D97706" : "#0284C7";
    public string FormattedCapacity => CapacityBytes > 0 ? FormatStorageBytes(CapacityBytes) : "--";
    public string FormattedFree => IsAlive ? (CapacityBytes > 0 || FreeBytes > 0 ? FormatStorageBytes(FreeBytes) : "--") : "-- (Mất tín hiệu)";
    public string FormattedUsed => CapacityBytes > 0 ? FormatStorageBytes(UsedBytes) : "--";
    public string StorageSummaryText => !IsAlive
        ? "-- (Mất tín hiệu)"
        : (CapacityBytes > 0 ? $"{FormatStorageBytes(FreeBytes)} trống / {FormatStorageBytes(CapacityBytes)}" : "--");

    public int ChunkCount => Math.Max(0, Raw.ChunkCount);
    public string ChunkCountText => ChunkCount.ToString("N0");

    public DateTime LastHeartbeatUtc => Raw.LastHeartbeat.Kind == DateTimeKind.Utc
        ? Raw.LastHeartbeat
        : (Raw.LastHeartbeat.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(Raw.LastHeartbeat, DateTimeKind.Utc)
            : Raw.LastHeartbeat.ToUniversalTime());

    public string LastHeartbeatText { get; }

    public UiDataServerItem(DataServerInfo raw, DateTime? utcNow = null)
    {
        Raw = raw ?? throw new ArgumentNullException(nameof(raw));
        LastHeartbeatText = FormatHeartbeatAge(LastHeartbeatUtc, utcNow ?? DateTime.UtcNow);
    }

    public static string FormatStorageBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;
        const double tb = gb * 1024.0;

        if (bytes < kb) return $"{bytes} B";
        if (bytes < mb) return $"{bytes / kb:F1} KB";
        if (bytes < gb) return $"{bytes / mb:F2} MB";
        if (bytes < tb) return $"{bytes / gb:F2} GB";
        return $"{bytes / tb:F2} TB";
    }

    private static string FormatHeartbeatAge(DateTime lastHeartbeatUtc, DateTime utcNow)
    {
        if (lastHeartbeatUtc == DateTime.MinValue)
            return "Chưa có";

        var elapsed = utcNow - lastHeartbeatUtc;
        if (elapsed < TimeSpan.Zero || elapsed.TotalSeconds < 1)
            return "Vừa xong";
        if (elapsed.TotalSeconds < 60)
            return $"{(int)elapsed.TotalSeconds}s trước";
        if (elapsed.TotalMinutes < 60)
            return $"{(int)elapsed.TotalMinutes}m trước";
        if (elapsed.TotalHours < 24)
            return $"{(int)elapsed.TotalHours}h trước";
        return $"{(int)elapsed.TotalDays}d trước";
    }
}

public sealed class UiRoleItem : INotifyPropertyChanged
{
    private bool _isSelected;
    public Action? SelectionChanged { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                SelectionChanged?.Invoke();
            }
        }
    }

    public RoleInfo Raw { get; }
    public string Id => Raw.Id;
    public string Name => Raw.Name;
    public RoleScope Scope => Raw.Scope;
    public bool BuiltIn => Raw.BuiltIn;
    public System.Collections.Generic.IReadOnlyList<string> Permissions => Raw.Permissions;

    public string ScopeLabel => Scope == RoleScope.System ? "System" : "Item";
    public string ScopeBadgeBackground => Scope == RoleScope.System ? "#EDE9FE" : "#E0F2FE";
    public string ScopeBadgeForeground => Scope == RoleScope.System ? "#5B21B6" : "#0369A1";
    public string KindLabel => BuiltIn ? "Mặc định" : "Tùy chỉnh";
    public string DisplayPrefix => BuiltIn ? "🔒 " : "★ ";
    public bool IsEditable => !BuiltIn;
    public string PermissionCountText => $"{Permissions.Count} quyền";

    public UiRoleItem(RoleInfo raw)
    {
        Raw = raw ?? throw new ArgumentNullException(nameof(raw));
    }
}

public sealed class UiPermissionItem : INotifyPropertyChanged
{
    private bool _isChecked;
    private bool _isEnabled = true;
    private readonly Action? _onChanged;

    public string Key { get; }
    public string Description { get; }
    public RoleScope Scope { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked != value)
            {
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
                _onChanged?.Invoke();
            }
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled != value)
            {
                _isEnabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UiPermissionItem(string key, string description, RoleScope scope, bool isChecked, bool isEnabled = true, Action? onChanged = null)
    {
        Key = key;
        Description = description;
        Scope = scope;
        _isChecked = isChecked;
        _isEnabled = isEnabled;
        _onChanged = onChanged;
    }
}

public sealed class UiMetadataNodeItem
{
    public MetadataNodeInfo Raw { get; }

    public string NodeId => Raw.NodeId;
    public string Address => Raw.Address;
    public MetadataNodeRole Role => Raw.Role;
    public bool IsLeader => Raw.IsLeader || Raw.Role == MetadataNodeRole.Leader;
    public bool IsCandidate => !IsLeader && Raw.Role == MetadataNodeRole.Candidate;
    public long Term => Raw.Term;
    public MetadataNodeHealth Health => Raw.Health;
    public bool IsAlive => Raw.Health == MetadataNodeHealth.Alive;
    public bool IsDown => Raw.Health == MetadataNodeHealth.Down;

    public string RoleText => IsLeader
        ? "★ LEADER"
        : IsCandidate
            ? "CANDIDATE"
            : "FOLLOWER";

    public string HealthText => Raw.Health switch
    {
        MetadataNodeHealth.Alive => "ALIVE",
        MetadataNodeHealth.Down => "DOWN",
        _ => "UNKNOWN",
    };

    public string HealthBadgeBackground => Raw.Health switch
    {
        MetadataNodeHealth.Alive => "#DCFCE7",
        MetadataNodeHealth.Down => "#FEE2E2",
        _ => "#F1F5F9",
    };

    public string HealthBadgeForeground => Raw.Health switch
    {
        MetadataNodeHealth.Alive => "#166534",
        MetadataNodeHealth.Down => "#991B1B",
        _ => "#475569",
    };

    public string TermText => $"Term {Term}";
    public long AppliedSeq => Raw.AppliedSeq;
    public string SyncText => IsDown
        ? "Mất kết nối"
        : AppliedSeq > 0
            ? $"Seq #{AppliedSeq:N0}"
            : "—";
    public string SyncForeground => IsDown
        ? "#DC2626"
        : AppliedSeq > 0
            ? "#0369A1"
            : "#64748B";

    public string RoleBadgeBackground => IsLeader
        ? "#FEF3C7"
        : IsCandidate
            ? "#FFEDD5"
            : "#F1F5F9";

    public string RoleBadgeForeground => IsLeader
        ? "#92400E"
        : IsCandidate
            ? "#C2410C"
            : "#475569";

    public string CardBackground => IsLeader
        ? "#F0F9FF"
        : IsCandidate
            ? "#FFF7ED"
            : "#F8FAFC";

    public string CardBorderBrush => IsLeader
        ? "#0284C7"
        : IsCandidate
            ? "#FDBA74"
            : "#E2E8F0";

    public string CardBorderThickness => IsLeader ? "2" : "1";

    public UiMetadataNodeItem(MetadataNodeInfo raw)
    {
        Raw = raw ?? throw new ArgumentNullException(nameof(raw));
    }
}
