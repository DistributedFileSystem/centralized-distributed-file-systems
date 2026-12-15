# Sơ đồ luồng màn hình tổng thể (Screen Flow) – Stage 1 & Stage 2

Tài liệu này mô tả kiến trúc điều hướng hoàn chỉnh (Dual-Shell) và toàn bộ luồng nghiệp vụ của ứng dụng Desktop Client (`Dfs.Client.Desktop` – Avalonia UI) ở bản phát hành cuối **v2.0.0**.

---

## 1. Sơ đồ trạng thái điều hướng tổng quát (Dual-Shell Architecture)

```mermaid
stateDiagram-v2
    [*] --> LoginView: Khởi động App (Chưa có Session)

    state LoginView {
        [*] --> EnteringCredentials
        EnteringCredentials --> Authenticating: Bấm "ĐĂNG NHẬP" / Enter
        Authenticating --> EnteringCredentials: Lỗi (Unauthorized / Forbidden / Unavailable)
    }

    LoginView --> UserShell: User thường HOẶC chọn chế độ "User Client"
    LoginView --> AdminShell: Admin / Auditor (chế độ "Tự động" hoặc "Admin Panel")

    state UserShell {
        [*] --> FileBrowser
        FileBrowser --> TransferManager: Sidebar "Hàng đợi truyền tải" / Download
        TransferManager --> FileBrowser: Sidebar "Tệp tin của tôi"

        FileBrowser --> VersionHistoryDialog: Nút "Lịch sử" / Context Menu
        VersionHistoryDialog --> TransferManager: Tải xuống phiên bản quá khứ

        FileBrowser --> ReplicationStatusDialog: Nút "Bản sao" / Context Menu (Stage 2)
        ReplicationStatusDialog --> FileBrowser: Đóng hộp thoại

        TransferManager --> ConflictDialog: Upload trả về ErrorCode.Conflict
        ConflictDialog --> TransferManager: Reload bản mới / Save as Copy
    }

    state AdminShell {
        [*] --> AdminPanel
        state AdminPanel {
            [*] --> UsersTab
            UsersTab --> GroupsTab
            GroupsTab --> GrantsTab
            GrantsTab --> RoleEditorTab
        }
        AdminPanel --> ClusterRaftView: Sidebar "Trạng thái cụm (Cluster)"
        AdminPanel --> AuditLogView: Sidebar "Nhật ký Audit (Audit Log)"
        ClusterRaftView --> RepairProgressView: Xem tiến độ tự phục hồi (S3-08)
        ClusterRaftView --> AdminPanel: Chuyển tab quản trị
        AuditLogView --> AdminPanel: Chuyển tab quản trị
    }

    UserShell --> LoginView: Bấm "Thoát" (ResetForLogout)
    AdminShell --> LoginView: Bấm "Thoát" (Dispose AutoRefresh + ResetForLogout)
```

---

## 2. Quy tắc điều hướng theo quyền RBAC (`MainViewModel`)

Sau khi `LoginAsync(username, password)` thành công, `MainViewModel.OnLoginSuccess` đánh giá tập `SystemRoles` và `Permissions` để định tuyến:

- **`HasAdminPanelAccess`:** Có role `r-admin` hoặc bất kỳ quyền `user.manage`, `group.manage`, `role.manage`.
- **`CanViewAudit`:** Có quyền `audit.view`.
- **`CanViewCluster`:** Có quyền `cluster.view`.
- **Chế độ khởi động trên `LoginView`:**
  - `Tự động (Auto)`: Mở `AdminShell` nếu là Admin/Auditor, ngược lại mở `UserShell`.
  - `User Client`: Luôn mở `UserShell` (cho phép Admin thao tác tệp tin trực tiếp khi cần).
  - `Admin Panel`: Mở `AdminShell` nếu tài khoản có quyền quản trị/giám sát; nếu là user thường vẫn tự động về `UserShell`.
- **Đăng xuất (`ExecuteLogout`):** Gọi `LogoutAsync()`, dừng bộ đếm auto-refresh của `ClusterStatusViewModel`, gọi `LoginViewModel.ResetForLogout()` (xóa `Password`, tắt hiển thị mật khẩu, xóa `ErrorMessage`, xóa `Username` nếu không bật `RememberMe`) rồi quay về `LoginView`.

---

## 3. Các luồng nghiệp vụ cốt lõi (Stage 1 + Stage 2)

### Luồng 1: Xác thực & Kết nối HA Multi-Endpoint
1. Người dùng nhập tài khoản, mật khẩu, chế độ giao diện và địa chỉ Metadata Server (`127.0.0.1:7000` hoặc danh sách nhiều node phân cách bằng dấu phẩy cho Raft failover).
2. Khi nhấn **ĐĂNG NHẬP** (hoặc `Enter`), client tự động thử kết nối qua `METADATA_ENDPOINTS`, thực hiện bắt tay `Hello` (hỗ trợ TLS khi cấu hình `TLS_CA_CERT`) và gọi `LoginAsync`.
3. Lỗi `Unauthorized`, `Forbidden` (tài khoản bị khóa), hoặc `Unavailable` (mất kết nối cụm) được hiển thị ngay trên banner đỏ.

### Luồng 2: Duyệt thư mục, Quản lý tệp & Kiểm tra Bản sao
1. `UserShell` mở mặc định màn hình [02. Trình duyệt tập tin](02-file-browser.md) với cây thư mục bên trái, thanh Breadcrumb/nhập đường dẫn thủ công (`Enter` xác nhận, `Esc` hủy) và toolbar tự xuống dòng (`WrapPanel`, phím tắt `F5`).
2. Các thao tác `CreateFolder`, `Rename`, `Move`, `DeleteItem` đều chạy qua hộp thoại xác nhận và báo lỗi `Forbidden` / `AlreadyExists` rõ ràng.
3. Trên tệp tin bất kỳ, người dùng có thể:
   - Mở [04. Lịch sử phiên bản](04-version-history.md) để xem các version write-once và tải lại bản cũ.
   - Mở [09. Trạng thái bản sao](09-replication-status.md) để kiểm tra phân bổ 3 replica trên các Data Server theo từng chunk 4 MB.

### Luồng 3: Tải lên / Tải xuống & Xử lý Xung đột (`Conflict`)
1. Khi bấm **Tải xuống** ở File Browser hoặc Version History, hộp thoại hệ điều hành (`SaveFilePickerAsync`) mở ra để chọn vị trí lưu cục bộ, sau đó xếp tác vụ vào [03. Quản lý truyền tải](03-transfers.md) và hiển thị badge số tác vụ đang chạy trên sidebar `UserShell`.
2. Khi Upload tệp có `baseVersion` cũ hơn máy chủ (`ErrorCode.Conflict`), hệ thống mở [05. Hộp thoại Xử lý xung đột](05-conflict-dialog.md) cho phép so sánh 2 cột và chọn **Lưu thành bản sao mới (Save as Copy)** hoặc **Tải lại bản mới nhất (Reload)**.

### Luồng 4: Quản trị RBAC, Custom Roles & Audit Log
1. Trong `AdminShell`, Quản trị viên thao tác trên 4 phân hệ của [06. Bảng điều khiển quản trị](06-admin-panel.md): **Người dùng**, **Nhóm quyền (Master-Detail)**, **Cấp quyền (Grants — tự khóa nút Thu hồi với quyền kế thừa)** và [11. Vai trò & Quyền (Role Editor)](11-role-editor.md).
2. Quản trị viên hoặc Auditor truy cập [12. Nhật ký Kiểm toán (Audit Log Viewer)](12-audit-log-viewer.md) để lọc thao tác theo User, khoảng thời gian (Calendar Date Picker), trạng thái `Allowed` / `Denied`.

### Luồng 5: Giám sát Cụm Raft HA & Tự phục hồi (Self-Healing)
1. Tab **Trạng thái cụm (Cluster)** mở [08. Cụm Raft & Data Servers](08-cluster-raft.md) (nâng cấp từ [07. Cluster Status](07-cluster-status.md)), tự động làm mới mỗi 3 giây để theo dõi Leader hiện tại, Term, trạng thái 3 Metadata Nodes và 5 Data Servers (thanh dung lượng đổi màu theo ngưỡng `<80%` / `80–90%` / `>=90%`).
2. Khi một Data Server gặp sự cố và hệ thống kích hoạt `CopyChunk`, tiến độ phục hồi được theo dõi theo đặc tả [10. Tiến độ Tự phục hồi Dữ liệu](10-repair-progress.md).

---

## 4. Liên kết toàn bộ 12 màn hình chi tiết

### Stage 1 (Core MVP)
- [01. Màn hình Đăng nhập](01-login.md)
- [02. Trình duyệt tập tin & Cây thư mục](02-file-browser.md)
- [03. Quản lý truyền tải Tải lên / Tải xuống](03-transfers.md)
- [04. Hộp thoại Lịch sử phiên bản](04-version-history.md)
- [05. Hộp thoại Xử lý xung đột phiên bản](05-conflict-dialog.md)
- [06. Bảng điều khiển quản trị](06-admin-panel.md)
- [07. Màn hình Giám sát cụm lưu trữ (Stage 1)](07-cluster-status.md)

### Stage 2 (Raft HA, Replication, Governance & Self-Healing)
- [08. Màn hình Cụm Raft & Trạng thái Metadata Nodes (S1-11)](08-cluster-raft.md)
- [09. Màn hình Trạng thái Nhân bản Theo Tệp (S2-08)](09-replication-status.md)
- [10. Màn hình Tiến độ Tự phục hồi Dữ liệu (S3-08)](10-repair-progress.md)
- [11. Màn hình Quản lý Vai trò & Quyền hạn – Role Editor (S1-10)](11-role-editor.md)
- [12. Màn hình Nhật ký Kiểm toán – Audit Log Viewer (S2-06)](12-audit-log-viewer.md)
