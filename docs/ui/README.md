# Tài liệu Thiết kế Giao diện Cuối (Final GUI Design) – Stage 1 & Stage 2

> **Nhiệm vụ:** `[S3-06] Tài liệu GUI design cuối` (Issue `#71`, tổng hợp từ `M1-08` và `S1-09` · Assignee: `@khanhnguyn2709`).  
> **Phạm vi:** Chuẩn hóa ngôn ngữ thị giác (Design System), kiến trúc điều hướng 2 Shell, sơ đồ luồng màn hình, ma trận ánh xạ mã nguồn và đặc tả chi tiết toàn bộ **12 màn hình** ứng dụng Desktop Client (`Dfs.Client.Desktop` – Avalonia UI 11, `.NET 10 LTS`) cho bản phát hành **v2.0.0**.

---

## 1. Mục tiêu và Nguyên tắc thiết kế

1. **Đa nền tảng nhất quán (Cross-platform):** Giao diện chạy ổn định, không vỡ layout hay lệch tương phản trên cả **Windows 10/11** và **Linux (Ubuntu/Debian)** bằng cách cố định `RequestedThemeVariant="Light"` trong `App.axaml` kết hợp sidebar tối độ tương phản cao.
2. **Phân tách không gian theo vai trò (Dual-Shell Architecture):** Tách biệt rành mạch giữa **User Shell** (duyệt tệp, truyền tải, phiên bản, bản sao) và **Admin Shell** (quản trị người dùng, nhóm, grant, role editor, giám sát cụm Raft/Data Server, nhật ký kiểm toán) theo đúng quyền RBAC trả về từ `LoginResponse`.
3. **Phản hồi thời gian thực (Non-blocking UI):** Mọi thao tác I/O mạng phân tán (kết nối Metadata Leader, truyền chunk 4 MB trực tiếp với Data Server, auto-refresh cụm 3 giây) đều chạy bất đồng bộ với thanh tiến độ, tốc độ, ETA và banner cảnh báo lỗi rõ ràng.
4. **Bảo mật & Minh bạch phân quyền:** Tự động ẩn/khóa các thao tác không có quyền (`user.manage`, `group.manage`, `role.manage`, `audit.view`, `cluster.view`), hiển thị mã lỗi nghiệp vụ dễ hiểu (`Unauthorized`, `Forbidden`, `Conflict`, `Unavailable`) và không để lộ đường dẫn tài liệu nội bộ trên UI.

---

## 2. Hệ thống thiết kế (Final Design Tokens)

Thiết kế cuối sử dụng phong cách **Clean Light Surface + Deep Slate Sidebar** (Tailwind-inspired), nhất quán toàn bộ giữa XAML thực tế và tài liệu đặc tả.

### 2.1. Bảng màu chuẩn (Color Palette)

| Token / Vai trò | Mã HEX | Ứng dụng thực tế trong `Dfs.Client.Desktop` |
|---|---|---|
| **Sidebar Dark Surface** | `#0F172A` / `#090D16` | Thanh điều hướng bên trái của `UserShellView` và `AdminShellView`, khung hồ sơ người dùng |
| **Sidebar Border** | `#1E293B` | Đường viền phân tách header/footer sidebar và nền nút Thoát |
| **User Primary (Sky)** | `#0284C7` | Màu nhấn chính của User Shell, nút hành động chính (Đăng nhập, Tải lên, Làm mới, active tab User) |
| **User Accent Soft** | `#EFF6FF` / `#E0F2FE` / `#38BDF8` | Nền badge, tab filter đang chọn, badge đếm tác vụ truyền tải đang chạy |
| **Admin Primary (Violet)** | `#7C3AED` | Màu nhấn chính của Admin Shell, logo Admin, active tab điều hướng Admin |
| **Admin Accent Soft** | `#3B0764` / `#A78BFA` / `#C084FC` | Badge vai trò `SYSTEM ADMIN` / `AUDITOR` trên sidebar Admin |
| **App Background** | `#F1F5F9` / `#F8FAFC` | Nền màn hình đăng nhập, nền panel phụ, nền bảng header và thẻ KPI |
| **Card / Content Surface** | `#FFFFFF` | Nền vùng nội dung chính, bảng danh sách, hộp thoại modal |
| **Border / Divider** | `#E2E8F0` / `#CBD5E1` | Viền thẻ, viền ô nhập liệu (`TextBox`), đường kẻ phân chia bảng |
| **Text Primary** | `#1E293B` / `#334155` | Tiêu đề, tên tệp, nội dung bảng chính |
| **Text Secondary** | `#64748B` / `#475569` | Mô tả phụ, nhãn cột, thời gian, kích thước |
| **Success (Emerald)** | `#059669` / `#ECFDF5` / `#DCFCE7` | Trạng thái `ALIVE`, `Healthy`, hoàn tất SHA-256, thông báo thành công |
| **Warning (Amber)** | `#D97706` / `#FEF3C7` | Cảnh báo xung đột phiên bản (`Conflict`), dung lượng `80–90%`, `UnderReplicated`, Data Server `DEAD` |
| **Danger (Rose/Red)** | `#E11D48` / `#DC2626` / `#FEF2F2` | Nút Xóa/Thu hồi, lỗi xác thực/mất kết nối, trạng thái `DEAD` / `Lost` / `Denied`, dung lượng `>=90%` |

### 2.2. Quy chuẩn Typography

- **Font hệ thống (UI Sans):** Mặc định FluentTheme (`Inter` nhúng sẵn qua `Avalonia.Fonts.Inter`, fallback `Segoe UI` trên Windows và `Noto Sans`/`Ubuntu` trên Linux).
- **Font kỹ thuật (Monospace):** `Consolas, Cascadia Mono, monospace` — dùng cho địa chỉ `IP:Port`, đường dẫn DFS (`/projects/...`), `Grant ID`, `Node ID`, mã băm `SHA-256`, `Chunk ID`.
- **Thang kích thước chữ:**
  - **Page / Modal Title:** `18px` (`Bold`, `#1E293B`)
  - **Section / Sidebar Brand:** `15–16px` (`Bold` / `SemiBold`)
  - **Navigation & Body:** `12–13px` (`Medium` / `Regular`)
  - **KPI Label / Badge / Caption:** `10–11px` (`SemiBold` / `Bold`, chữ hoa cho nhãn KPI)

### 2.3. Quy chuẩn Thành phần giao diện (UI Components)

- **Buttons:** Bo góc `4–6px`, `Cursor="Hand"` trên nút điều hướng; Primary (`#0284C7` hoặc `#7C3AED`, chữ trắng), Secondary (`#F8FAFC`, viền `#E2E8F0`), Danger (`#FFF5F5` / `#FEF2F2`, chữ `#E11D48`).
- **Adaptive Toolbars:** Các thanh công cụ nhiều nút (`FileBrowserView`, `TransferManagerView`, `AuditLogView`) dùng `WrapPanel` để tránh bị cắt nút ở độ phân giải chuẩn `1280 × 800`.
- **Inputs (`TextBox` / `ComboBox`):** Cao `32–36px`, bo góc `4–6px`, viền `#CBD5E1`, vô hiệu hóa đồng loạt khi `IsBusy = true`.
- **Modal Dialogs:** Overlay nền tối bán trong suốt chính giữa cửa sổ, tiêu đề rõ ràng, có nút đóng/hủy an toàn (`VersionHistoryView`, `ConflictDialogView`, `ReplicationStatusView`, các hộp thoại CRUD trong FileBrowser & AdminPanel).
- **Status Banners:** Thông báo thành công (`#ECFDF5`), cảnh báo (`#FEF3C7`), lỗi (`#FEF2F2`) đặt cố định phía trên danh sách kèm nút đóng `✕`.

---

## 3. Ma trận ánh xạ Toàn bộ 12 Màn hình (Stage 1 + Stage 2)

| # | Giai đoạn | Màn hình & Tài liệu đặc tả | Mã nguồn View / ViewModel | API chính (`IDfsClient`) | Trạng thái |
|---|---|---|---|---|---|
| 01 | Stage 1 | [01. Màn hình Đăng nhập](01-login.md) | `LoginView` / `LoginViewModel` | `LoginAsync`, `LogoutAsync` | Hoàn thiện |
| 02 | Stage 1 | [02. Trình duyệt tập tin & Cây thư mục](02-file-browser.md) | `FileBrowserView` / `FileBrowserViewModel` | `ListDirAsync`, `StatAsync`, `CreateFolderAsync`, `RenameAsync`, `MoveAsync`, `DeleteItemAsync` | Hoàn thiện |
| 03 | Stage 1 | [03. Quản lý truyền tải](03-transfers.md) | `TransferManagerView` / `TransferManagerViewModel` | `UploadFileAsync`, `DownloadFileAsync` | Hoàn thiện |
| 04 | Stage 1 | [04. Hộp thoại Lịch sử phiên bản](04-version-history.md) | `VersionHistoryView` / `VersionHistoryViewModel` | `ListVersionsAsync`, `DownloadFileAsync` (theo `version`) | Hoàn thiện |
| 05 | Stage 1 | [05. Hộp thoại Xử lý xung đột phiên bản](05-conflict-dialog.md) | `ConflictDialogView` / `ConflictDialogViewModel` | `StatAsync`, `DownloadFileAsync`, `UploadFileAsync` (`baseVersion=0`) | Hoàn thiện |
| 06 | Stage 1 | [06. Bảng điều khiển quản trị](06-admin-panel.md) | `AdminPanelView` / `AdminPanelViewModel` | `ListUsersAsync`, `CreateUserAsync`, `SetUserDisabledAsync`, `ResetPasswordAsync`, `ListGroupsAsync`, `CreateGroupAsync`, `AddGroupMemberAsync`, `RemoveGroupMemberAsync`, `ListGrantsAsync`, `CreateGrantAsync`, `RevokeGrantAsync` | Hoàn thiện |
| 07 | Stage 1 | [07. Giám sát cụm lưu trữ (Stage 1)](07-cluster-status.md) | `ClusterStatusView` / `ClusterStatusViewModel` | `ClusterStatusAsync` | Đã nâng cấp lên `08` |
| 08 | Stage 2 | [08. Cụm Raft & Metadata Nodes (S1-11)](08-cluster-raft.md) | `ClusterStatusView` / `ClusterStatusViewModel` | `ClusterStatusAsync` (`MetadataNodes`, `LeaderId`, `Term`, `DataServers`) | Hoàn thiện |
| 09 | Stage 2 | [09. Trạng thái Nhân bản Theo Tệp (S2-08)](09-replication-status.md) | `ReplicationStatusView` / `ReplicationStatusViewModel` | `GetFileReplicationStatusAsync` | Hoàn thiện |
| 10 | Stage 2 | [10. Tiến độ Tự phục hồi Dữ liệu (S3-08)](10-repair-progress.md) | *(Theo dõi tại issue `#73` – Quân)* | `RepairProgress` (`ClusterStatusAsync` / repair metrics) | Theo đặc tả S3-08 |
| 11 | Stage 2 | [11. Quản lý Vai trò & Quyền hạn (S1-10)](11-role-editor.md) | `RoleEditorView` / `RoleEditorViewModel` | `ListRolesAsync`, `CreateRoleAsync`, `UpdateRoleAsync`, `DeleteRoleAsync` | Hoàn thiện |
| 12 | Stage 2 | [12. Nhật ký Kiểm toán (S2-06)](12-audit-log-viewer.md) | `AuditLogView` / `AuditLogViewModel` | `ListAuditAsync`, `ListUsersAsync` | Hoàn thiện |

**Tài liệu điều hướng & kiểm thử đi kèm:**
- [Sơ đồ luồng màn hình tổng thể (Screen Flow – Stage 1 & 2)](screen-flow.md)
- [Bảng Kiểm Thử Giao Diện Người Dùng (GUI Test Checklist)](gui-test-checklist.md)

---

## 4. Tài liệu tham chiếu
- Yêu cầu chức năng: [docs/requirements.md](../requirements.md)
- Kiến trúc tổng thể: [docs/architecture.md](../architecture.md)
- Đặc tả giao thức và mã lỗi: [docs/protocol.md](../protocol.md)
- Cơ chế xác thực và phân quyền: [docs/rbac.md](../rbac.md)
- Kế hoạch triển khai: [docs/plan.md](../plan.md)
- Kế hoạch kiểm thử: [docs/test-plan.md](../test-plan.md)
