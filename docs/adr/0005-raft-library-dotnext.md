# ADR-0005: Chọn DotNext.Net.Cluster làm thư viện Raft cho Stage 2

- Trạng thái: Accepted
- Ngày: 2026-12-06
- Người đề xuất: Tân (tankhangkm12)

## Context
Ở Stage 1, Metadata Server chạy single-node với `MetadataStore` ghi `oplog.jsonl` rồi apply vào SQLite (ADR-0003). Để đạt khả năng chịu lỗi 1 node trong cụm 3 Metadata Server ở Stage 2 (`2/3 quorum`), chúng ta cần một lớp consensus Raft chạy native trên `.NET 10`, cắm phía sau interface `IMetadataStore` mà không thay đổi schema SQLite hay các handler nghiệp vụ hiện có.

## Options
1. **`DotNext.Net.Cluster` (6.15.0)** – thư viện Raft native cho .NET:
   - Ưu: hỗ trợ trực tiếp `net10.0`, tích hợp trong process C# không cần dịch vụ ngoài, cung cấp đầy đủ `RaftCluster`, `RaftCluster.TcpConfiguration`, `WriteAheadLog` bền vững và interface `IStateMachine` phù hợp với mô hình command log của ADR-0003.
   - Nhược: cần tự viết adapter tuần tự hóa `IMetadataCommand`, ánh xạ `EndPoint` nội bộ sang `ClientAddress`, và triển khai snapshot compaction ở bước S1-03.
2. **Tự cài đặt Raft từ đầu (self-implemented Raft)**:
   - Ưu: toàn quyền kiểm soát giao thức và mã nguồn.
   - Nhược: độ phức tạp và rủi ro bug cao (split-vote, term safety, log matching, crash recovery), vượt quá ngân sách thời gian và không cần thiết khi đã có thư viện chuẩn.
3. **Dùng hệ thống consensus ngoài (`etcd` / `Consul`)**:
   - Ưu: đã được kiểm chứng thực tế ở quy mô production.
   - Nhược: thêm tiến trình/container vận hành ngoài .NET, phải đồng bộ hoặc thay thế SQLite cục bộ, đi ngược lại thiết kế nhúng gọn nhẹ của ADR-0003.

### Kết quả spike trên `.NET 10`
Đã kiểm chứng `DotNext.Net.Cluster` 6.15.0 với cụm 3 node loopback dùng `RaftCluster` + `RaftCluster.TcpConfiguration` + `WriteAheadLog` (`FlushOnCommit = true`) + `IStateMachine` gắn với SQLite:
- Bầu leader tự động và hội tụ `LeaderAddress` trên cả 3 node.
- Commit command với `2/3 quorum` và replicate sang cả 3 SQLite state machine.
- Ghi/đọc vào follower bị từ chối bằng `ErrorCode.NotLeader` kèm `details["leader"]`.
- Khi 1/3 node tắt vẫn commit bình thường; khi 2/3 node tắt không thể commit (bảo toàn quorum).
- Khi leader hiện tại tắt, 2 node còn lại bầu leader mới và giữ nguyên toàn bộ dữ liệu đã commit.

## Decision
Chọn **`DotNext.Net.Cluster` 6.15.0** làm thư viện Raft cho Stage 2, đóng gói trong project mới `src/Dfs.Consensus` và triển khai `RaftMetadataStore` phía sau `IMetadataStore`.

## Consequences
- Mọi `IMetadataCommand` phải giữ tính deterministic (ID, timestamp, hash sinh trước khi replicate) và được tuần tự hóa thống nhất qua `CommandCodec`.
- Thao tác ghi chỉ thành công khi đạt `2/3 quorum` commit; mọi đọc/ghi gửi nhầm sang follower trả về `NotLeader` kèm địa chỉ leader để client tự chuyển hướng.
- Bước tiếp theo (S1-03) sẽ tích hợp SQLite snapshot compaction vào `WriteAheadLog` / `IStateMachine` để giới hạn kích thước log và tăng tốc khởi động lại node.
- Bước S1-04 sẽ cấu hình cụm 3 Metadata Server trên Docker Compose và CI workflow.
