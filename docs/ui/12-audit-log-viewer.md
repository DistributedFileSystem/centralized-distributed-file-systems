# Màn hình Nhật ký Kiểm toán (Audit Log Viewer)

> Thuộc giai đoạn **Stage 2 (Security & Auditing – Final v2.0.0)** – Yêu cầu: **FR-08, FR-09**, liên kết với **[S2-06 #63]** (do Nguyên `@khanhnguyn2709` triển khai tại PR `#148`, sử dụng API `ListAudit` từ **[M3-04]** của Nhất `@duynhat1504`).  
> **Mã nguồn triển khai:** `src/Dfs.Client.Desktop/Views/AuditLogView.axaml`, `src/Dfs.Client.Desktop/ViewModels/AuditLogViewModel.cs`, `src/Dfs.Client.Desktop/Models/AuditLogModels.cs`.

---

## 1. Mục tiêu màn hình
Cung cấp giao diện tra cứu lịch sử mọi thao tác thay đổi dữ liệu và các yêu cầu bị từ chối truy cập (`Forbidden` / `Unauthorized`) trên hệ thống DFS. Giúp Quản trị viên (`Admin`) hoặc Kiểm toán viên (`Auditor` có quyền `audit.view`) lọc nhanh theo người dùng, khoảng thời gian và trạng thái cho phép/từ chối.

---

## 2. Wireframe trực quan (ASCII Mockup)

```
+---------------------------------------------------------------------------------------------------------+
| Admin Control Panel  |  [ Người dùng ]  [ Nhóm quyền ]  [ Grants ]  [ Vai trò ]  [ ★ Nhật ký Audit ]    |
+---------------------------------------------------------------------------------------------------------+
|  NHẬT KÝ KIỂM TOÁN HỆ THỐNG (AUDIT LOG VIEWER)                                        [ 🔄 Tải lại ]     |
+---------------------------------------------------------------------------------------------------------+
|  Bộ lọc:                                                                                                |
|  Người dùng: [ Tất cả / Nhập userId... v ]   Từ ngày: [ 2026-11-20 ]   Đến ngày: [ 2026-12-05 ]         |
|  Trạng thái: (o) Tất cả   ( ) Cho phép (Allowed)   ( ) Bị từ chối (Denied)   Giới hạn: [ 100 v ]        |
|  [ 🔍 Áp dụng bộ lọc ]   [ ↺ Xóa bộ lọc ]                                                               |
+---------------------------------------------------------------------------------------------------------+
|  Thống kê nhanh: Tổng hiển thị: 100 bản ghi  |  Cho phép: 86  |  Bị từ chối: 14                         |
+---------------------------------------------------------------------------------------------------------+
|                                                                                                         |
|  +---------------------------------------------------------------------------------------------------+  |
|  | Seq  | Thời gian (Local)    | Người dùng | Hành động (Action) | Mục tiêu (Target)        | Kết quả |  |
|  +------+----------------------+------------+--------------------+--------------------------+---------+  |
|  | #142 | 05/12/2026 22:45:10  | u-demo     | CreateUpload       | /projects/report.pdf     | ALLOWED |  |
|  | #141 | 05/12/2026 22:42:03  | u-guest    | DeleteItem         | /finance/salaries.xlsx   | DENIED  |  |
|  | #140 | 05/12/2026 22:40:18  | u-admin    | CreateGrant        | /projects/alpha          | ALLOWED |  |
|  | #139 | 05/12/2026 22:35:00  | u-tan      | Login              | session                  | DENIED  |  |
|  +---------------------------------------------------------------------------------------------------+  |
|                                                                                                         |
|  [i] Ghi chú: Chỉ tài khoản có quyền 'audit.view' (Admin / Auditor) mới xem được nhật ký kiểm toán.     |
+---------------------------------------------------------------------------------------------------------+
```

---

## 3. Ánh xạ Contract & Quy tắc hiển thị (`Dfs.Shared` & `protocol.md`)

1. **API sử dụng (`IDfsClient`):**
   - `ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken cancellationToken = default)`
   - Trả về `IReadOnlyList<AuditEntry>` với các trường:
     - `Seq` (`long`): Số thứ tự tuần tự trong nhật ký (sắp xếp mới nhất lên trên).
     - `Time` (`DateTime`): Thời gian UTC từ server, hiển thị chuyển sang giờ địa phương (`dd/MM/yyyy HH:mm:ss`).
     - `UserId` (`string`): Định danh người dùng thực hiện yêu cầu.
     - `Action` (`string`): Tên hành động (ví dụ: `Login`, `CreateUpload`, `CommitUpload`, `DeleteItem`, `CreateGrant`, `RevokeGrant`, `CreateRole`,...).
     - `Target` (`string`): Đường dẫn tệp/thư mục hoặc đối tượng bị tác động.
     - `Allowed` (`bool`): `true` → Badge xanh lá **`ALLOWED`** (`#DCFCE7` / `#166534`); `false` → Badge đỏ **`DENIED`** (`#FEE2E2` / `#991B1B`).
2. **Phân quyền truy cập màn hình (`RBAC` - `docs/rbac.md`):**
   - Tài khoản phải có quyền `Permission.AuditView` (`audit.view`) mới thấy tab **Nhật ký Audit** (ví dụ `Admin` hoặc `Auditor` — lưu ý `Auditor` chỉ có `cluster.view` + `audit.view`, nên khi `Auditor` đăng nhập vào `AdminShell`, các tab `Người dùng`, `Nhóm`, `Grants`, `Vai trò` sẽ tự động ẩn).
   - Nếu gọi `ListAuditAsync` khi không đủ quyền, hiển thị thông báo lỗi `Forbidden` rõ ràng.
3. **Bộ lọc phía Server & Client + Calendar Date Picker + Empty State:**
   - `from`, `to` (chọn trực quan bằng `CalendarDatePicker`), `userId` (phân giải hiển thị username từ `ListUsersAsync`), `limit` (mặc định `100`, tối đa `1000` theo `protocol.md`) truyền trực tiếp qua tham số của `ListAuditAsync(...)`.
   - Bộ lọc trạng thái (`Tất cả` / `Allowed` / `Denied`) lọc nhanh in-memory trên danh sách kết quả nhận về để phản hồi tức thì.
   - Khi không có bản ghi nào khớp bộ lọc, hiển thị Empty State thân thiện kèm nút **Xóa bộ lọc**.
   - Phục vụ trực tiếp kiểm thử **`T-07`** (`docs/test-plan.md`): khi `Guest` thử upload vào `/projects`, bị từ chối `Forbidden` và xuất hiện dòng `ALLOWED = false` (`DENIED`) ngay đầu bảng.

---

## 4. Liên kết tài liệu
- Sơ đồ luồng: [screen-flow.md](screen-flow.md)
- Bảng điều khiển quản trị: [06-admin-panel.md](06-admin-panel.md)
- Kế hoạch kiểm thử: [docs/test-plan.md](../test-plan.md)
- Đặc tả giao thức: [docs/protocol.md](../protocol.md)
