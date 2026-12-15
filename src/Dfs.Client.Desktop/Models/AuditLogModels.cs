using System;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.Models;

public sealed record UiAuditUserOption(string? UserId, string DisplayLabel)
{
    public override string ToString() => DisplayLabel;
}

public sealed class UiAuditEntryItem
{
    private readonly string? _resolvedUsername;

    public AuditEntry Raw { get; }

    public long Seq => Raw.Seq;
    public DateTime Time => Raw.Time;
    public string UserId => Raw.UserId;
    public string UserDisplay => string.IsNullOrWhiteSpace(_resolvedUsername) ? UserId : _resolvedUsername;
    public string UserTooltip => string.IsNullOrWhiteSpace(_resolvedUsername) ? UserId : $"{_resolvedUsername} ({UserId})";
    public string Action => Raw.Action;
    public string ActionDisplay => Action switch
    {
        "Login" => "Đăng nhập",
        "Logout" => "Đăng xuất",
        "ListDir" => "Xem thư mục",
        "Stat" => "Xem thông tin tệp",
        "ListVersions" => "Xem lịch sử phiên bản",
        "CreateFolder" => "Tạo thư mục",
        "Rename" => "Đổi tên",
        "Move" => "Di chuyển",
        "DeleteItem" => "Xóa tệp / thư mục",
        "CreateUpload" => "Bắt đầu tải tệp lên",
        "CommitUpload" => "Hoàn tất lưu tệp",
        "AbortUpload" => "Hủy tải tệp lên",
        "Open" => "Tải tệp xuống",
        "ReportBadReplica" => "Báo bản sao lỗi",
        "ReplicationStatus" => "Xem trạng thái bản sao",
        "CreateUser" => "Tạo tài khoản",
        "SetUserDisabled" => "Khóa / Mở khóa tài khoản",
        "ResetPassword" => "Đặt lại mật khẩu",
        "CreateGroup" => "Tạo nhóm",
        "DeleteGroup" => "Xóa nhóm",
        "SetGroupMember" => "Cập nhật thành viên nhóm",
        "CreateRole" => "Tạo vai trò mới",
        "UpdateRole" => "Cập nhật quyền vai trò",
        "CreateGrant" => "Cấp quyền truy cập",
        "RevokeGrant" => "Thu hồi quyền truy cập",
        _ => Action
    };
    public string Target => Raw.Target;
    public bool Allowed => Raw.Allowed;

    public string SeqText => $"#{Seq}";
    public string FormattedTime => Time.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
    public string ResultText => Allowed ? "ALLOWED" : "DENIED";
    public string DisplayResultText => Allowed ? "Thành công" : "Bị từ chối";
    public string ResultBadgeBackground => Allowed ? "#DCFCE7" : "#FEE2E2";
    public string ResultBadgeForeground => Allowed ? "#166534" : "#991B1B";

    public UiAuditEntryItem(AuditEntry raw, string? resolvedUsername = null)
    {
        Raw = raw ?? throw new ArgumentNullException(nameof(raw));
        _resolvedUsername = resolvedUsername;
    }
}
