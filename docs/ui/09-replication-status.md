# Màn hình Trạng thái Nhân bản Theo Tệp (Replication Status View)

> Thuộc giai đoạn **Stage 2 (Replication Factor = 3 – Final v2.0.0)** – Yêu cầu: **FR-23, FR-24**, liên kết với **[S2-08 #65]** (do Quân `@dvquan0516` triển khai tại PR `#152`, dựa trên thiết kế **[S1-09]** của Nguyên `@khanhnguyn2709`).  
> **Mã nguồn triển khai:** `src/Dfs.Client.Desktop/Views/ReplicationStatusView.axaml`, `src/Dfs.Client.Desktop/ViewModels/ReplicationStatusViewModel.cs`, `src/Dfs.Client.Desktop/Models/ReplicationStatusModels.cs`.

---

## 1. Mục tiêu màn hình
Hiển thị chi tiết phân bố các bản sao (replicas) của từng **Chunk 4 MB** thuộc một tệp tin trên các Data Server (mục tiêu **3 bản sao trên 3 laptop khác nhau** theo `S2-04`, `S2-05`). Giúp người dùng và quản trị viên nhận diện ngay các chunk đang **thiếu bản sao (Under-replicated)** hoặc **mất toàn bộ bản sao (Unavailable)** khi có máy tắt hoặc lỗi ổ cứng.

---

## 2. Wireframe trực quan (ASCII Mockup)

```
+---------------------------------------------------------------------------------------------------+
|  [≡] TRẠNG THÁI NHÂN BẢN DỮ LIỆU: /projects/dfs/big_dataset.zip                         [-] [x]   |
+---------------------------------------------------------------------------------------------------+
|  Tệp tin: big_dataset.zip (Version: v3 | 12.0 MB | 3 chunks | Replication Factor mục tiêu: 3)     |
|  Tổng quan sức khỏe:  [!] UNDER-REPLICATED (2/3 chunks đủ 3 bản sao, 1 chunk thiếu bản sao)       |
|                                                                                                   |
|  Bộ lọc: [ Tất cả (3) ]  [ Đủ 3 bản sao (2) ]  [ Thiếu bản sao (1) ]       |  [ 🔄 Làm mới ]      |
+---------------------------------------------------------------------------------------------------+
|                                                                                                   |
|  +---------------------------------------------------------------------------------------------+  |
|  | Chunk # | Chunk ID     | Kích thước | Số bản sao | Trạng thái         | Vị trí các bản sao  |  |
|  +---------+--------------+------------+------------+--------------------+---------------------+  |
|  | 0       | c-9f81a2b3   | 4.0 MB     | 3 / 3      | [v] HEALTHY        | ds-1 (Laptop 1)     |  |
|  |         |              |            |            |                    | ds-2 (Laptop 2)     |  |
|  |         |              |            |            |                    | ds-4 (Laptop 4)     |  |
|  +---------+--------------+------------+------------+--------------------+---------------------+  |
|  | 1       | c-4d12e8f0   | 4.0 MB     | 2 / 3      | [!] DEGRADED       | ds-1 (Laptop 1)     |  |
|  |         |              |            |            | (Thiếu 1 bản sao)  | ds-3 (Laptop 3)     |  |
|  |         |              |            |            |                    | [x] ds-5 (DEAD)     |  |
|  +---------+--------------+------------+------------+--------------------+---------------------+  |
|  | 2       | c-77c019aa   | 4.0 MB     | 3 / 3      | [v] HEALTHY        | ds-2 (Laptop 2)     |  |
|  |         |              |            |            |                    | ds-3 (Laptop 3)     |  |
|  |         |              |            |            |                    | ds-4 (Laptop 4)     |  |
|  +---------------------------------------------------------------------------------------------+  |
|                                                                                                   |
|  [i] Quy tắc đặt bản sao (S2-05): 3 bản sao của cùng 1 chunk luôn nằm trên 3 laptop khác nhau.    |
|      Các chunk [!] DEGRADED sẽ được Repair Manager tự động sao chép bù sang node khỏe mạnh.       |
|                                                                                       [ Đóng ]    |
+---------------------------------------------------------------------------------------------------+
```

---

## 3. Điểm kích hoạt & Thành phần giao diện

1. **Điểm mở màn hình:**
   - Từ **File Browser** ([02-file-browser.md](02-file-browser.md)): Bấm nút **"🧬 Bản sao"** trên thanh công cụ hoặc nhấp chuột phải vào tệp tin → chọn **"🧬 Trạng thái bản sao..."**.
   - Dữ liệu lấy trực tiếp từ `IDfsClient.GetFileReplicationStatusAsync(path)`.
2. **Các trạng thái sức khỏe từng Chunk (Replica Status Badges):**
   - `HEALTHY` (Xanh lá `#DCFCE7` / `#166534`): Có đủ `>= 3` bản sao nằm trên các node `Alive` ở các host/laptop khác nhau.
   - `DEGRADED` / `UNDER-REPLICATED` (Vàng cam `#FEF3C7` / `#92400E`): Còn `1` hoặc `2` bản sao `Alive` (vẫn đọc được qua Read Fallback `S2-02`, nhưng cần sửa chữa).
   - `UNAVAILABLE` (Đỏ `#FEE2E2` / `#991B1B`): `0` bản sao `Alive` (tạm thời không thể đọc tệp).
   - `OVER-REPLICATED` (Xanh dương `#E0F2FE` / `#0369A1`): Có `> 3` bản sao (chờ `S3-04` dọn bản sao thừa sau khi node cũ bật lại).
3. **Thông tin chi tiết mỗi bản sao & Read Fallback (`FR-24`):**
   - Hiển thị `NodeId`, `Address`, trạng thái node (`ALIVE` / `DEAD`), và dấu xác nhận đặt trên **host/laptop khác nhau** (không trùng `hostId`).
   - Với các chunk ở trạng thái `DEGRADED` (`1–2` bản sao `Alive`), ghi chú rõ khả năng **đọc liên tục (Read Fallback)**: client tự động chuyển sang bản sao khỏe tiếp theo nếu Data Server đầu tiên mất kết nối hoặc sai SHA-256.

---

## 4. Liên kết tài liệu
- Sơ đồ luồng: [screen-flow.md](screen-flow.md)
- Trình duyệt tập tin: [02-file-browser.md](02-file-browser.md)
- Tiến độ tự phục hồi: [10-repair-progress.md](10-repair-progress.md)
- Đặc tả giao thức: [docs/protocol.md](../protocol.md)
