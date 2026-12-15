# Màn hình Cụm Raft & Trạng thái Metadata Nodes (Stage 2 Cluster View)

> Thuộc giai đoạn **Stage 2 (HA: Raft – Final v2.0.0)** – Yêu cầu: **FR-21, FR-22, FR-26**, liên kết với **[S1-11 #56]** (do Quân `@dvquan0516` triển khai tại PR `#131`, `#139`, dựa trên thiết kế **[S1-09]** của Nguyên `@khanhnguyn2709`).  
> **Mã nguồn triển khai:** `src/Dfs.Client.Desktop/Views/ClusterStatusView.axaml`, `src/Dfs.Client.Desktop/ViewModels/ClusterStatusViewModel.cs`.

---

## 1. Mục tiêu màn hình
Mở rộng màn hình Giám sát cụm Stage 1 ([07-cluster-status.md](07-cluster-status.md)) để hiển thị đồng thời **3 Metadata Nodes (Raft Quorum)** cùng **5 Data Servers**. Người quản trị thấy rõ node Metadata nào đang là **Leader**, node nào là **Follower**, số **Term** hiện tại, chỉ số **OpLog / Commit Index**, và quan sát được quá trình bầu chọn lại Leader mới khi Leader cũ bị tắt (failover).

---

## 2. Wireframe trực quan (ASCII Mockup)

```
+---------------------------------------------------------------------------------------------------------+
| Centralized Distributed File System (DFS) - Cụm Raft & Lưu trữ (Stage 2)                      [-] [o] [x]|
+---------------------------------------------------------------------------------------------------------+
| [Logo DFS]  | GIÁM SÁT CỤM METADATA (RAFT) & DATA SERVERS | Tự động làm mới: [v] 3s   | [admin v][Thoát]|
+---------------------------------------------------------------------------------------------------------+
|                                                                                                         |
|  === 1. CỤM METADATA NODES (RAFT QUORUM: 3 NODES - QUORUM 2/3) ===                                      |
|                                                                                                         |
|  +------------------------------+  +------------------------------+  +------------------------------+   |
|  | [★ LEADER] meta-1            |  | [FOLLOWER] meta-2            |  | [FOLLOWER] meta-3            |   |
|  | Địa chỉ: 192.168.10.11:7000  |  | Địa chỉ: 192.168.10.12:7000  |  | Địa chỉ: 192.168.10.13:7000  |   |
|  | Raft Term: 4                 |  | Raft Term: 4                 |  | Raft Term: 4                 |   |
|  | Commit Index: 1,248          |  | Commit Index: 1,248          |  | Commit Index: 1,248          |   |
|  | Trạng thái: [v] ONLINE       |  | Trạng thái: [v] ONLINE       |  | Trạng thái: [v] ONLINE       |   |
|  | Nhịp tim cuối: 1s trước      |  | Nhịp tim cuối: 1s trước      |  | Nhịp tim cuối: 2s trước      |   |
|  +------------------------------+  +------------------------------+  +------------------------------+   |
|                                                                                                         |
|  [i] Thông báo Raft: Nếu Leader hiện tại (meta-1) ngừng hoạt động, client tự retry qua NotLeader        |
|      redirect sang Leader mới được bầu (Term tăng +1, thời gian bầu chọn <= 5 giây).                    |
|                                                                                                         |
|---------------------------------------------------------------------------------------------------------|
|                                                                                                         |
|  === 2. TỔNG QUAN & 5 DATA SERVERS (STAGE 1 + STAGE 2) ===                                              |
|  Quorum: 3/3 Metadata Alive | Data Servers: 5/5 Alive | Dung lượng trống: 380 GB / 500 GB | Chunks: 32,450|
|                                                                                                         |
|  +---------------------------------------------------------------------------------------------------+  |
|  | Node ID | Địa chỉ (IP:Port)      | Trạng thái | Dung lượng (Trống / Tổng)   | Số chunk | Nhịp tim |  |
|  +---------+------------------------+------------+-----------------------------+----------+----------+  |
|  | ds-1    | 192.168.10.11:7001     | [v] ALIVE  | 78.5 GB / 100 GB  [===    ] | 6,420    | 1s trước |  |
|  | ds-2    | 192.168.10.12:7001     | [v] ALIVE  | 72.0 GB / 100 GB  [===    ] | 6,850    | 2s trước |  |
|  | ...     | ...                    | ...        | ...                         | ...      | ...      |  |
|  +---------------------------------------------------------------------------------------------------+  |
+---------------------------------------------------------------------------------------------------------+
```

---

## 3. Thành phần & Trạng thái hiển thị

1. **Khu vực Raft Metadata Quorum (3 Thẻ Metadata Node):**
   - **Vai trò Raft (Role Badge):**
     - `LEADER` (Màu vàng/xanh nổi bật `#FEF3C7` / `#0284C7` + viền thẻ nổi bật): Node duy nhất tiếp nhận lệnh ghi và điều phối heartbeat.
     - `FOLLOWER` (Màu xám trung tính `#F1F5F9` / `#475569`): Node đồng bộ log từ Leader.
     - `CANDIDATE` (Màu cam `#FFEDD5` / `#C2410C`): Hiển thị thoáng qua trong lúc đang bầu chọn Leader mới.
     - `OFFLINE / UNREACHABLE` (Màu đỏ `#FEE2E2` / `#991B1B`): Node mất kết nối.
   - **Chỉ số Raft:** `Term` (số nhiệm kỳ), `CommitIndex` (vị trí OpLog đã commit), `Endpoint` (`IP:Port`), `LastHeartbeat`.
2. **Tự động cập nhật khi đổi Leader (Failover Live Update - FR-21, FR-22):**
   - Chu kỳ polling mỗi **3 giây** (tái sử dụng `IsAutoRefreshEnabled`).
   - Khi `DfsClient` gặp lỗi `NotLeader` (`details.leader`) và tự chuyển hướng sang Leader mới (`S1-05`), màn hình hiển thị thông báo trạng thái nhẹ màu xanh dương (*"Đã tự động chuyển kết nối sang Leader mới: meta-2 (Term 5)"*) thay vì báo lỗi đỏ gây gián đoạn, đồng thời cập nhật thẻ `LEADER` mới.
   - Nếu mất Quorum (`< 2/3` Metadata Node sống), hiển thị Banner đỏ cảnh báo: *"Mất Raft Quorum — Hệ thống tạm ngưng tiếp nhận thao tác ghi"*.
3. **Chỉ báo bảo mật kết nối & Liên kết Repair (FR-26):**
   - Thanh trạng thái cụm hiển thị badge chế độ truyền tải: `🔒 TLS Enabled` (khi bật TLS ở `S3-03`) hoặc `🔓 Plain TCP (Stage 1/Dev)`.
   - Khi phát hiện có Data Server `DEAD` hoặc có chunk thiếu bản sao, hiển thị nút chuyển nhanh **[ 🔧 Xem tiến độ tự phục hồi ]** sang [10-repair-progress.md](10-repair-progress.md).
4. **Khu vực Data Servers:**
   - Kế thừa toàn bộ bảng 5 Data Servers, ProgressBar đổi màu theo ngưỡng (`<80%`, `80–90%`, `>=90%`) từ [07-cluster-status.md](07-cluster-status.md).

---

## 4. Kịch bản kiểm thử liên quan (`S1-12` Failover)
- Tắt Metadata node đang làm `LEADER` → Trong vòng vài giây, một trong hai `FOLLOWER` còn lại chuyển sang badge `LEADER` với `Term` tăng lên, dữ liệu đã commit vẫn nguyên vẹn.
- Bật lại node cũ → Node cũ quay lại với vai trò `FOLLOWER` và đồng bộ `CommitIndex` bắt kịp Leader mới.

---

## 5. Liên kết tài liệu
- Sơ đồ luồng: [screen-flow.md](screen-flow.md)
- Phiên bản Stage 1: [07-cluster-status.md](07-cluster-status.md)
- Tiến độ tự phục hồi: [10-repair-progress.md](10-repair-progress.md)
- Quy trình triển khai HA: [docs/deployment.md](../deployment.md)
