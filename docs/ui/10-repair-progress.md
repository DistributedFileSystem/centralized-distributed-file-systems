# Màn hình Tiến độ Tự phục hồi Dữ liệu (Repair Progress View)

> Thuộc giai đoạn **Stage 2 (Self-Healing – Final v2.0.0)** – Yêu cầu: **FR-25**, liên kết với **[S3-08 #73]** (do Quân `@dvquan0516` phụ trách triển khai dựa trên thiết kế **[S1-09]** / **[S3-06]** của Nguyên `@khanhnguyn2709`; backend `RepairManager` & `CopyChunk` đã hoàn tất tại PR `#153`).

---

## 1. Mục tiêu màn hình
Theo dõi thời gian thực hoạt động của **Repair Manager** (`S3-05`) khi hệ thống phát hiện một Data Server bị `DEAD` quá ngưỡng và tự động kích hoạt lệnh `CopyChunk` để nhân bản bù các chunk thiếu sang Data Server khỏe mạnh khác. Người quản trị quan sát được **số chunk thiếu bản sao giảm dần về `0`** và lịch sử dọn bản sao thừa (`S3-04`).

---

## 2. Wireframe trực quan (ASCII Mockup)

```
+---------------------------------------------------------------------------------------------------------+
| Centralized Distributed File System (DFS) - Tiến độ tự phục hồi (Self-Healing Repair)         [-] [o] [x]|
+---------------------------------------------------------------------------------------------------------+
| [Logo DFS]  | TỰ PHỤC HỒI DỮ LIỆU (REPAIR PROGRESS)     | Tự động làm mới: [v] 2s     | [admin v][Thoát]|
+---------------------------------------------------------------------------------------------------------+
|                                                                                                         |
|  === 1. TỔNG QUAN TIẾN ĐỘ PHỤC HỒI (REPAIR SUMMARY) ===                                                 |
|                                                                                                         |
|  +------------------------+  +------------------------+  +------------------------+  +---------------+  |
|  | CHUNK THIẾU BẢN SAO    |  | ĐANG SAO CHÉP (COPY)   |  | ĐÃ PHỤC HỒI (SESSION)  |  | BẢN THỪA CHỜ  |  |
|  | 14 chunks              |  | 3 tác vụ song song     |  | 128 chunks             |  | DỌN (GC)      |  |
|  | (Đang giảm dần về 0)   |  | CopyChunk đang chạy    |  | Tỉ lệ thành công: 100% |  | 0 chunks      |  |
|  +------------------------+  +------------------------+  +------------------------+  +---------------+  |
|                                                                                                         |
|  Tiến độ đợt phục hồi hiện tại: [========================================          ]  80% (128 / 160)   |
|  Trạng thái Repair Manager: [●] ĐANG PHỤC HỒI (Nguồn sự cố: ds-5 DEAD)                                  |
|                                                                                                         |
|---------------------------------------------------------------------------------------------------------|
|                                                                                                         |
|  === 2. HÀNG ĐỢI CÁC CHUNK ĐANG XỬ LÝ (ACTIVE & RECENT REPAIR TASKS) ===                                |
|  Bộ lọc: [ Tất cả ]  [ Đang phục hồi ]  [ Đã xong ]  [ Lỗi ]                                            |
|                                                                                                         |
|  +---------------------------------------------------------------------------------------------------+  |
|  | Chunk ID   | Tệp liên quan           | Bản sao | Nguồn -> Đích          | Trạng thái    | Tiến độ  |  |
|  +------------+-------------------------+---------+------------------------+---------------+----------+  |
|  | c-4d12e8f0 | /projects/big_data.zip  | 2 -> 3  | ds-1 -> ds-4           | [●] Copying   | 65%      |  |
|  | c-88b31c20 | /projects/model.onnx    | 2 -> 3  | ds-2 -> ds-3           | [●] Copying   | 30%      |  |
|  | c-11a09f42 | /docs/slides_v2.pptx    | 2 -> 3  | ds-3 -> ds-1           | [v] Repaired  | 100%     |  |
|  | c-0092bc11 | /docs/architecture.pdf  | 4 -> 3  | Xóa bản thừa tại ds-5  | [v] Pruned    | 100%     |  |
|  +---------------------------------------------------------------------------------------------------+  |
+---------------------------------------------------------------------------------------------------------+
```

---

## 3. Thành phần & Luồng dữ liệu

1. **4 Thẻ KPI Tổng quan:**
   - **Chunk thiếu bản sao (Under-replicated Chunks):** Con số trọng tâm — phải thấy **giảm dần về `0`** khi Repair Manager chạy xong.
   - **Đang sao chép (`CopyChunk`):** Số tác vụ `CopyChunk` đang truyền trực tiếp giữa Data Server nguồn (còn bản sao khỏe) sang Data Server đích (khác host).
   - **Đã phục hồi:** Tổng số chunk đã bổ sung đủ 3 bản sao kèm kiểm tra SHA-256 thành công.
   - **Bản thừa chờ dọn (Over-replicated / GC):** Số bản sao thừa khi node cũ bật lại, chờ tiến trình dọn dẹp (`S3-04`).
2. **Thanh tiến độ tổng (Overall Recovery ProgressBar):**
   - Hiển thị tỷ lệ phần trăm đã phục hồi trên tổng số chunk bị ảnh hưởng trong đợt sự cố hiện tại.
   - Khi `Under-replicated Chunks == 0`, trạng thái chuyển sang Badge xanh lá: **`[v] HỆ THỐNG KHỎE MẠNH (Tất cả chunk đủ 3 bản sao)`**.
3. **Bảng tác vụ phục hồi:**
   - Liệt kê `ChunkId`, `FilePath`, số bản sao `Before -> After` (ví dụ `2 -> 3`), chiều chuyển dữ liệu (`SourceNode -> TargetNode`), trạng thái (`Queued`, `Copying`, `Verifying SHA-256`, `Repaired`, `Pruned`, `Failed`).
4. **Cơ chế cập nhật:**
   - Auto-refresh mỗi **2 giây** khi đang có quá trình phục hồi; cho phép tạm dừng auto-refresh hoặc bấm làm mới thủ công.

---

## 4. Liên kết tài liệu
- Sơ đồ luồng: [screen-flow.md](screen-flow.md)
- Cụm Raft & Data Servers: [08-cluster-raft.md](08-cluster-raft.md)
- Trạng thái nhân bản theo tệp: [09-replication-status.md](09-replication-status.md)
- Kiến trúc hệ thống: [docs/architecture.md](../architecture.md)
