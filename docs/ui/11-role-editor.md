# Màn hình Quản lý Vai trò & Quyền hạn (Role Editor View)

> Thuộc giai đoạn **Stage 2 (Raft + RBAC Custom Roles – Final v2.0.0)** – Yêu cầu: **FR-08, FR-09**, liên kết với **[S1-10 #55]** (do Nguyên `@khanhnguyn2709` triển khai tại PR `#146`, gọi API từ backend **[S1-06]** của Nhất `@duynhat1504`).  
> **Mã nguồn triển khai:** `src/Dfs.Client.Desktop/Views/RoleEditorView.axaml`, `src/Dfs.Client.Desktop/ViewModels/RoleEditorViewModel.cs`.

---

## 1. Mục tiêu màn hình
Tích hợp vào **Admin Panel** ([06-admin-panel.md](06-admin-panel.md)) như một tab con thứ 4 (**"Vai trò (Roles)"**), cho phép quản trị viên có quyền `role.manage`:
- Xem danh sách các vai trò hệ thống mặc định (**Built-in Roles**) và các vai trò tùy chỉnh (**Custom Roles**).
- Tạo vai trò tùy chỉnh mới (`CreateRole`) với phạm vi (`RoleScope.System` hoặc `RoleScope.Item`).
- Bật/tắt từng quyền chi tiết (tick permissions) và lưu cập nhật (`UpdateRole`).

---

## 2. Wireframe trực quan (ASCII Mockup)

```
+---------------------------------------------------------------------------------------------------------+
| Admin Control Panel  |  [ Người dùng ]  [ Nhóm quyền ]  [ Cấp quyền (Grants) ]  [ ★ Vai trò (Roles) ]   |
+---------------------------------------------------------------------------------------------------------+
|  QUẢN LÝ VAI TRÒ & PHÂN QUYỀN CHI TIẾT (ROLE EDITOR)                    [ + Tạo vai trò mới ] [ Làm mới ]|
+---------------------------------------------------------------------------------------------------------+
|  DANH SÁCH VAI TRÒ (Roles)             |  CHI TIẾT QUYỀN CỦA VAI TRÒ: Custom_Auditor                    |
|  [ Tìm tên vai trò...              ]   |  Mã vai trò: r-custom-01 | Phạm vi (Scope): System             |
|                                        |  Loại: Custom Role (Cho phép chỉnh sửa quyền)                  |
|  +----------------------------------+  |----------------------------------------------------------------|
|  | [Lock] Admin          (System)   |  |  NHÓM QUYỀN HỆ THỐNG (Chỉ hiển thị khi Scope = System):           |
|  | [Lock] Auditor        (System)   |  |   [ ] user.manage    (Tạo, khóa, đặt lại mật khẩu user)        |
|  | [Lock] Owner          (Item)     |  |   [ ] group.manage   (Tạo nhóm, thêm/xóa thành viên nhóm)      |
|  | [Lock] Editor         (Item)     |  |   [ ] role.manage    (Tạo và chỉnh sửa vai trò tùy chỉnh)      |
|  | [Lock] Viewer         (Item)     |  |   [v] cluster.view   (Xem trạng thái cụm Metadata/Data Server) |
|  | > Custom_Auditor      (System)   |  |   [ ] cluster.manage (Thao tác quản trị cụm lưu trữ)          |
|  |   Project_Reviewer    (Item)     |  |   [v] audit.view     (Xem nhật ký kiểm toán Audit Log)        |
|  +----------------------------------+  |                                                                |
|                                        |  [i] Quy tắc phạm vi: Vai trò phạm vi System chỉ chứa các      |
|                                        |      quyền System (vai trò Item chỉ hiển thị 8 quyền Item).    |
|                                        |                                                                |
|  [i] Vai trò Built-in (Admin, Auditor, |  [ Khôi phục chọn ban đầu ]        [ Lưu thay đổi quyền ]      |
|      Owner, Editor, Viewer) chỉ xem.   |                                    *(Enable khi có thay đổi)*  |
+---------------------------------------------------------------------------------------------------------+
```

---

## 3. Ánh xạ Contract & Quy tắc nghiệp vụ (`Dfs.Shared` & `protocol.md`)

1. **API sử dụng (`IDfsClient`):**
   - `ListRolesAsync()` → trả về `IReadOnlyList<RoleInfo>` (`Id`, `Name`, `Scope`, `BuiltIn`, `Permissions`).
   - `CreateRoleAsync(name, scope, permissions)` → yêu cầu quyền `Permission.RoleManage` (`role.manage`).
   - `UpdateRoleAsync(roleId, permissions)` → cập nhật danh sách quyền của vai trò.
   - `DeleteRoleAsync(roleId)` → xóa vai trò tùy chỉnh (chỉ cho phép khi `BuiltIn == false`).
2. **Ràng buộc hiển thị Built-in vs Custom Role & Tách biệt Scope (`docs/rbac.md`):**
   - 5 vai trò mặc định trong `BuiltInRoles` (`Admin`, `Auditor`, `Owner`, `Editor`, `Viewer`) có `BuiltIn == true`:
     - Hiển thị icon `[Lock]` / badge **`Mặc định`**.
     - **Vô hiệu hóa (Disable)** toàn bộ các checkbox permission và nút `Lưu thay đổi quyền` để tránh sửa nhầm vai trò gốc của hệ thống.
   - **Ràng buộc đúng Scope (`RoleScope.System` vs `RoleScope.Item`):**
     - Theo `docs/rbac.md`, mỗi vai trò chỉ được chứa các permission thuộc đúng `Scope` của nó (`UpdateRole` trả về `BadRequest` nếu gửi sai scope).
     - UI tự động lọc danh sách checkbox theo `SelectedRole.Scope` (và theo RadioButton Scope trong dialog tạo mới): chỉ hiển thị 6 quyền `System` cho role `System`, hoặc 8 quyền `Item` cho role `Item`.
   - **Trải nghiệm lưu thay đổi (Dirty Tracking):** Nút `Lưu thay đổi quyền` chỉ kích hoạt (`IsEnabled`) khi người dùng có thay đổi tick so với danh sách quyền gốc của vai trò đó.
   - Các vai trò tùy chỉnh (`BuiltIn == false`): Cho phép tick/untick các quyền tương ứng và bấm `Lưu thay đổi quyền`.
3. **Danh sách Permission chuẩn (khớp `Dfs.Shared.Security.Permission`):**
   - **System scope:** `user.manage`, `group.manage`, `role.manage`, `cluster.view`, `cluster.manage`, `audit.view`.
   - **Item scope:** `item.list`, `file.read`, `file.write`, `item.create`, `item.rename`, `item.delete`, `item.share`, `version.manage`.
4. **Tạo vai trò mới (Modal Dialog):**
   - Nhập tên vai trò (không rỗng, không trùng tên hiện có), chọn `RoleScope` (`System` hoặc `Item`), tick danh sách quyền mong muốn → gọi `CreateRoleAsync`, tự động chọn vai trò vừa tạo trong danh sách.
   - Sau khi tạo xong, vai trò mới lập tức xuất hiện trong dropdown chọn Role ở tab **Cấp quyền (Grants)**.

---

## 4. Liên kết tài liệu
- Sơ đồ luồng: [screen-flow.md](screen-flow.md)
- Bảng điều khiển quản trị: [06-admin-panel.md](06-admin-panel.md)
- Mô hình phân quyền RBAC: [docs/rbac.md](../rbac.md)
