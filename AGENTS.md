# AGENTS.md – Context chuẩn cho mọi AI Agent làm việc trên repo này

> File này dùng chung cho mọi AI agent (Claude, Codex, Cursor, Gemini, Copilot, …). [CLAUDE.md](CLAUDE.md) chỉ import file này (`@AGENTS.md`), nên mọi cập nhật context cho agent đều thực hiện tại `AGENTS.md`.

## 1. Tổng quan dự án

- **Đồ án cuối kỳ – Đề tài 7, phần B:** Hệ thống lưu trữ và truy xuất tệp tin phân tán theo mô hình **centralized metadata** (kiến trúc master–worker tương tự GFS / HDFS): **Metadata Server** quản lý namespace, version, RBAC, audit log và vị trí chunk; **Data Server** lưu nội dung chunk và xác thực data token.
- **Nhóm thực hiện:** 5 sinh viên. Yêu cầu bắt buộc chạy được trên **5 laptop trong cùng mạng LAN** và chạy cục bộ trên **1 máy bằng Docker Compose** (Desktop client chạy native trên Windows/Linux).
- **Quy ước ngôn ngữ:** Tài liệu trong repo viết bằng **tiếng Việt, giữ nguyên thuật ngữ tiếng Anh** (`CONTRIBUTING.md`, `docs/`). Giao tiếp với người dùng theo ngôn ngữ mà người dùng đang sử dụng.

## 2. Trạng thái hiện tại của codebase & CI

- **Branches chính:** `develop` (default branch, protected), `main` (protected, gắn tag release `vx.y.z`).
- **Stage 1 (M1–M3 – MVP):** Đã hoàn thiện trong [Dfs.sln](Dfs.sln) với `.NET 10 LTS` ([global.json](global.json)), Raw TCP framing, SQLite + `oplog.jsonl` + snapshot, RBAC + HMAC data token, Avalonia Desktop UI, Docker Compose 1 node metadata + 5 data node, và bộ Acceptance Tests độc lập.
- **Stage 2 (S1 Raft, S2 Replication, S3 Self-healing):**
  - Đã có hạ tầng Raft HA (`Dfs.Consensus` dùng `DotNext.Net.Cluster`), `ForwardChunk` pipeline x3, `CopyChunk` repair & dọn bản sao thừa, TLS (`TlsTransport`), CLI (`Dfs.Client.Cli`), và Compose HA ([deploy/docker-compose.ha.yml](deploy/docker-compose.ha.yml)).
  - Các màn hình GUI Stage 2 (`RoleEditor`, `AuditLogViewer`, UX polish, Cluster/Replication/Repair views) và kiểm thử liên quan đang được hoàn thiện theo từng issue PR vào `develop`.
- **CI/Automation đang hoạt động (GitHub Actions):**
  - [.github/workflows/build.yml](.github/workflows/build.yml): 4 jobs:
    1. `build-test`: `dotnet restore`, `dotnet build -c Release`, `dotnet test tests/Dfs.Tests/Dfs.Tests.csproj`, và `python3 -m unittest discover -s tests/deploy -p 'test_*.py' -v`.
    2. `acceptance-tests`: dựng Stage 1 Compose (`deploy/docker-compose.yml`) và chạy `tests/Dfs.AcceptanceTests`.
    3. `raft-failover-tests`: dựng Stage 2 HA Compose (`deploy/docker-compose.ha.yml`) và chạy `deploy/scripts/ci-raft-failover.sh`.
    4. `dataserver-failover-tests`: dựng Stage 2 HA Compose và chạy `deploy/scripts/ci-dataserver-failover.sh`.
  - [.github/workflows/docs.yml](.github/workflows/docs.yml): required check `markdown-links` (`lychee --offline --no-progress './**/*.md'`).
  - [.github/workflows/auto-ready.yml](.github/workflows/auto-ready.yml): tự động đẩy issue từ `Backlog` → `Ready` theo stage (`M1 → M2 → M3 → S1 → S2 → S3`) trên board **DFS - Task board**.
  - [.github/workflows/pr-review-notify.yml](.github/workflows/pr-review-notify.yml): gửi thông báo review PR vào `develop` / `main`.

## 3. Bản đồ toàn bộ tài liệu để truy xuất (Documentation Index)

Trước khi thiết kế, viết code, viết test hoặc sửa cấu hình, agent **bắt buộc** tra cứu đúng tài liệu nguồn dưới đây thay vì suy đoán.

### 3.1. Quy trình, kế hoạch & quản trị dự án

| Tài liệu | Nội dung cần tra cứu |
| --- | --- |
| [README.md](README.md) | Tổng quan đề tài, bảng công nghệ, thành viên, lệnh chạy nhanh Compose/LAN |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Gitflow, quy ước branch, vòng đời issue/PR, rule review/approve/admin bypass, rule sửa contract, test độc lập, CI & release |
| [docs/plan.md](docs/plan.md) | Phân công 5 thành viên, phạm vi thư mục theo role, timeline 4 tuần, danh sách toàn bộ milestone (`M1–M3`, `S1–S3`), acceptance criteria & `Blocked by #` |
| [docs/automation.md](docs/automation.md) | Cơ chế automation `Backlog → Ready` theo stage trên GitHub Project `DFS - Task board` |
| [.github/pull_request_template.md](.github/pull_request_template.md) | Template nội dung và checklist chuẩn khi mở PR |

### 3.2. Yêu cầu, kiến trúc & ADR

| Tài liệu | Nội dung cần tra cứu |
| --- | --- |
| [docs/requirements.md](docs/requirements.md) | Yêu cầu chức năng (`FR-01..FR-13` Stage 1, `FR-21..FR-26` Stage 2), phi chức năng (`NFR-01..NFR-08`), Out of scope |
| [docs/architecture.md](docs/architecture.md) | Kiến trúc Stage 1 & Stage 2, 9 **Design rules** bắt buộc, bảng cấu trúc solution |
| [docs/flows.md](docs/flows.md) | Sequence diagrams: Login, Upload, Abort/Retry Stage 2, Download + `ReportBadReplica`, Save conflict, Permission denied, Data Server Register/Heartbeat |
| [docs/adr/README.md](docs/adr/README.md) | Chỉ mục các Architecture Decision Records |
| [docs/adr/0000-template.md](docs/adr/0000-template.md) | Mẫu viết ADR mới khi có quyết định kiến trúc lớn |
| [docs/adr/0001-direct-data-access-with-signed-tokens.md](docs/adr/0001-direct-data-access-with-signed-tokens.md) | ADR-0001: Client truy cập Data Server trực tiếp bằng signed token |
| [docs/adr/0002-write-once-file-versions.md](docs/adr/0002-write-once-file-versions.md) | ADR-0002: File write-once versions (`baseVersion` → `Conflict`, giữ N version) |
| [docs/adr/0003-sqlite-op-log-metadata-store.md](docs/adr/0003-sqlite-op-log-metadata-store.md) | ADR-0003: SQLite + `oplog.jsonl` + snapshot sau store boundary `IMetadataStore` |
| [docs/adr/0004-rbac-model.md](docs/adr/0004-rbac-model.md) | ADR-0004: Mô hình RBAC (system role, group, grant theo cây thư mục) |
| [docs/adr/0005-raft-library-dotnext.md](docs/adr/0005-raft-library-dotnext.md) | ADR-0005: Chọn `DotNext.Net.Cluster` làm thư viện Raft cho Stage 2 |

### 3.3. Contract, giao thức, bảo mật & dữ liệu

> **Quy tắc contract:** `docs/protocol.md`, `docs/rbac.md`, message types/interfaces trong `Dfs.Shared` (`IMetadataStore`, `IAuthorizer`, `IDfsClient`) là contract chung — **chỉ Tân (`tankhangkm12`) được sửa** trong PR riêng và phải báo cho Quân + cả team.

| Tài liệu | Nội dung cần tra cứu |
| --- | --- |
| [docs/protocol.md](docs/protocol.md) | Frame format Raw TCP (`4B length + 1B type + payload`), JSON camelCase, bảng Message ID (`0x01..0xFF`), Stage 1 & Stage 2 messages (`ForwardChunk`, `CopyChunk`, `ReportBadReplica`, `NotLeader`), HMAC data token, `ErrorCode` |
| [docs/rbac.md](docs/rbac.md) | Khái niệm User/Group/Role/Grant, 6 quyền `System` & 8 quyền `Item`, 5 built-in roles (`r-admin`, `r-auditor`, `r-owner`, `r-editor`, `r-viewer`), bảng permission cho từng operation, luồng kiểm tra & kế thừa cây, session/data token, audit log |
| [docs/data-model.md](docs/data-model.md) | SQLite schema (`USERS`, `GROUPS`, `GROUP_MEMBERS`, `ROLES`, `ROLE_PERMISSIONS`, `GRANTS`, `ITEMS`, `FILE_VERSIONS`, `VERSION_CHUNKS`, `CHUNKS`, `CHUNK_LOCATIONS`, `DATA_SERVERS`, `SESSIONS`, `UPLOADS`, `AUDIT_LOG`, `APPLIED_SEQ`), định dạng `oplog.jsonl`, layout chunk & `index.db` trên Data Server |

### 3.4. Thiết kế giao diện & kiểm thử GUI (`docs/ui/`)

| Tài liệu | Nội dung cần tra cứu |
| --- | --- |
| [docs/ui/README.md](docs/ui/README.md) | Mục tiêu thiết kế, Design Tokens (Light/Dark palette, typography, UI components), danh mục toàn bộ màn hình Stage 1 & Stage 2 |
| [docs/ui/screen-flow.md](docs/ui/screen-flow.md) | State diagram điều hướng tổng thể & các luồng nghiệp vụ Desktop Client |
| [docs/ui/gui-test-checklist.md](docs/ui/gui-test-checklist.md) | Checklist kiểm thử thủ công UI/UX và bộ tài khoản kiểm thử mẫu |
| [docs/ui/01-login.md](docs/ui/01-login.md) | Màn hình Đăng nhập (Stage 1) |
| [docs/ui/02-file-browser.md](docs/ui/02-file-browser.md) | Trình duyệt tập tin & cây thư mục (Stage 1) |
| [docs/ui/03-transfers.md](docs/ui/03-transfers.md) | Quản lý truyền tải Upload / Download (Stage 1) |
| [docs/ui/04-version-history.md](docs/ui/04-version-history.md) | Hộp thoại Lịch sử phiên bản (Stage 1) |
| [docs/ui/05-conflict-dialog.md](docs/ui/05-conflict-dialog.md) | Hộp thoại Xử lý xung đột phiên bản `baseVersion` (Stage 1) |
| [docs/ui/06-admin-panel.md](docs/ui/06-admin-panel.md) | Bảng điều khiển quản trị: Users, Groups, Grants (Stage 1) |
| [docs/ui/07-cluster-status.md](docs/ui/07-cluster-status.md) | Giám sát cụm Data Servers (Stage 1) |
| [docs/ui/08-cluster-raft.md](docs/ui/08-cluster-raft.md) | Cụm Raft & trạng thái 3 Metadata Nodes / Leader (`S1-11`) |
| [docs/ui/09-replication-status.md](docs/ui/09-replication-status.md) | Trạng thái nhân bản chunk theo tệp (`S2-08`) |
| [docs/ui/10-repair-progress.md](docs/ui/10-repair-progress.md) | Tiến độ tự phục hồi dữ liệu Self-Healing (`S3-08`) |
| [docs/ui/11-role-editor.md](docs/ui/11-role-editor.md) | Quản lý Vai trò & Quyền hạn – Role Editor (`S1-10`) |
| [docs/ui/12-audit-log-viewer.md](docs/ui/12-audit-log-viewer.md) | Nhật ký Kiểm toán – Audit Log Viewer (`S2-06`) |

### 3.5. Phát triển, triển khai & kiểm thử

| Tài liệu | Nội dung cần tra cứu |
| --- | --- |
| [docs/development.md](docs/development.md) | Công cụ trên máy (.NET 10 SDK, IDE, Avalonia, Docker, SQLite, Wireshark), phát triển độc lập theo interface & `Dfs.Fakes`, quy ước log (`NODE_ID`, `requestId`) |
| [docs/deployment.md](docs/deployment.md) | Bố trí 5 laptop, toàn bộ biến môi trường (`NODE_ROLE`, `ADVERTISE_HOST`, `METADATA_ENDPOINTS`, `RAFT_PORT`, `RAFT_PEERS`, `TOKEN_KEY`, `TLS_*`, `REPLICATION_FACTOR`, `ALLOW_SAME_HOST_REPLICAS`, ...), Compose Stage 1/HA/LAN, firewall/failover/smoke-test scripts, LAN checklist |
| [docs/test-plan.md](docs/test-plan.md) | Chiến lược test độc lập (Unit / Integration / Failure `T-01..T-09`) và Demo script Stage 1 & Stage 2 |

## 4. Cấu trúc Solution & Hạ tầng mã nguồn

| Đường dẫn | Vai trò | Người phụ trách chính |
| --- | --- | --- |
| `src/Dfs.Shared` | Contract chung: messages, framing, `TlsTransport`, commands, `ErrorCode`, RBAC constants, `IDfsClient`, `IMetadataStore`, `IAuthorizer` (không chứa logic nghiệp vụ) | Tân (`tankhangkm12`) |
| `src/Dfs.MetadataServer` | Metadata Server: TCP host, session/auth/RBAC, namespace, chunk placement, HMAC signing, heartbeat monitor, GC, SQLite + op log + snapshot | Tân (core), Nhất (security), Cường (data path) |
| `src/Dfs.Consensus` | Raft adapter (`DotNext.Net.Cluster`) sau `IMetadataStore`: `RaftMetadataStore`, `CommandCodec`, `SqliteRaftSnapshot` | Tân (`tankhangkm12`) |
| `src/Dfs.DataServer` | Data Server: TCP host, chunk files + `index.db`, token verification, SHA-256 checksum, `ForwardChunk` pipeline, `CopyChunk`, heartbeat | Cường (`khongpc-ptit`) |
| `src/Dfs.Client.Core` | Client SDK: `DfsClient`, failover theo `METADATA_ENDPOINTS`, `NotLeader` redirect, upload/download chunk song song, TLS | Cường / Nhất |
| `src/Dfs.Client.Desktop` | Desktop App (Avalonia MVVM, Windows + Linux), gọi `IDfsClient` (hiện khởi tạo `DfsClient` trong `App.axaml.cs`) | Nguyên (`khanhnguyn2709`), Quân (`dvquan0516` - edge views) |
| `src/Dfs.Client.Cli` | CLI client cho thao tác dòng lệnh và kiểm thử TLS / backend | Tân / Dev team |
| `src/Dfs.Fakes` | `FakeMetadataServer`, `FakeDataServer`, `FakeDfsClient` phục vụ dev/test độc lập | Nhất (`duynhat1504`) |
| `tests/Dfs.Tests` | Unit & integration tests của dev (`Client`, `Consensus`, `Contract`, `DataServer`, `Fakes`, `Framing`, `Metadata`, `Security`, `Store`) | Toàn team |
| `tests/Dfs.AcceptanceTests` | Black-box acceptance tests qua TCP thật (chỉ tham chiếu `Dfs.Shared`, không tham chiếu server hay `Dfs.Client.Core`) | Chỉ Quân (`dvquan0516`) |
| `tests/deploy` | Python tests kiểm tra cấu hình Docker Compose, env, scripts (`test_m3_02_deploy.py`, `test_s1_04_ha_compose.py`, `test_s2_01_dataserver_failover.py`) | Tân (`tankhangkm12`) |
| `deploy/` | `Dockerfile`, `docker-compose.yml`, `docker-compose.ha.yml`, `node.yml`, `entrypoint.sh`, `env/*.example.env`, `scripts/*` | Tân (`tankhangkm12`) |

## 5. Quyết định kiến trúc & Design Rules (bắt buộc tuân thủ)

| Chủ đề | Quyết định đã chốt | Nguồn |
| --- | --- | --- |
| Data path | **Direct:** Client lấy chunk location + HMAC signed token từ Metadata, sau đó đọc/ghi chunk trực tiếp với Data Server | [ADR-0001](docs/adr/0001-direct-data-access-with-signed-tokens.md) |
| Transport | **Raw TCP** (`4B length + 1B type + payload`), JSON camelCase, handshake `Hello(protocolVersion=1)`; Stage 2 hỗ trợ TLS (`SslStream`) qua `TLS_*` | [docs/protocol.md](docs/protocol.md) |
| Auth & RBAC | User PBKDF2-SHA256, session token phía server (8h), RBAC phân cấp (`System` + `Item`, kế thừa xuống cây), `IAuthorizer` tách biệt store, audit log via `RecordAudit` | [ADR-0004](docs/adr/0004-rbac-model.md), [docs/rbac.md](docs/rbac.md) |
| File & Version | **Write-once versions**, `baseVersion` → `Conflict`, giữ `KEEP_VERSIONS`, GC chunk mồ côi | [ADR-0002](docs/adr/0002-write-once-file-versions.md) |
| Metadata store | **SQLite + `oplog.jsonl` + snapshot**; Stage 2 cắm `DotNext.Net.Cluster` Raft qua cùng boundary `IMetadataStore` | [ADR-0003](docs/adr/0003-sqlite-op-log-metadata-store.md), [ADR-0005](docs/adr/0005-raft-library-dotnext.md) |
| Replication | Metadata dùng Raft (strong consistency, `2/3 quorum`); Chunk dùng replication x3 qua pipeline `ForwardChunk` + `CopyChunk` repair | [docs/architecture.md](docs/architecture.md) |
| Deployment | Cùng `deploy/Dockerfile`; không có CD, build image tại máy bằng `--build`; luôn quảng bá `ADVERTISE_HOST` (LAN IP), không dùng IP nội bộ container | [docs/deployment.md](docs/deployment.md) |

**9 Design rules (chi tiết trong [docs/architecture.md](docs/architecture.md)):**
1. Mọi thay đổi metadata phải là một `IMetadataCommand` serialize được; không code nào sửa SQLite ngoài việc apply command.
2. Một đường ghi duy nhất qua `IMetadataStore`.
3. Command phải **deterministic** (ID, timestamp, hash, chunk placement sinh *trước* khi ghi log).
4. Op log / Raft log là source of truth; SQLite dựng lại được từ snapshot + log.
5. Endpoint metadata luôn là list (`METADATA_ENDPOINTS`).
6. Đọc metadata luôn từ leader (`NotLeader` trả `details.leader` để redirect).
7. Chunk location luôn là list (`targets`).
8. Data Server không biết user/RBAC, chỉ xác thực chữ ký HMAC data token.
9. Mọi node quảng bá `ADVERTISE_HOST:PORT` truy cập được từ ngoài container.

## 6. Lệnh Build, Test & Vận hành chuẩn

```bash
# Restore, build và chạy unit tests (khớp CI build-test)
dotnet restore Dfs.sln
dotnet build Dfs.sln --no-restore -c Release
dotnet test tests/Dfs.Tests/Dfs.Tests.csproj --no-build -c Release
python3 -m unittest discover -s tests/deploy -p 'test_*.py' -v

# Lọc nhanh test theo namespace (ví dụ phần Client GUI)
dotnet test tests/Dfs.Tests/Dfs.Tests.csproj --no-restore -c Release --filter "FullyQualifiedName~Client"

# Chạy Desktop Client
dotnet run --project src/Dfs.Client.Desktop/Dfs.Client.Desktop.csproj

# Chạy cluster 1 máy Stage 1 (1 metadata + 5 data) và Acceptance Tests
docker compose -f deploy/docker-compose.yml --env-file deploy/env/local.example.env up -d --build
dotnet test tests/Dfs.AcceptanceTests/Dfs.AcceptanceTests.csproj -c Release
docker compose -f deploy/docker-compose.yml --env-file deploy/env/local.example.env down -v --remove-orphans

# Chạy cluster 1 máy Stage 2 HA (3 metadata Raft + 5 data)
docker compose -f deploy/docker-compose.ha.yml --env-file deploy/env/local.example.env --profile metadata --profile data up -d --build
```

## 7. Quy tắc bắt buộc cho AI Agent khi thao tác trên repo

1. **Đọc ngữ cảnh trước khi sửa:** Luôn đọc code xung quanh, contract liên quan ([docs/protocol.md](docs/protocol.md), [docs/rbac.md](docs/rbac.md)) và tài liệu thiết kế ([docs/ui/](docs/ui/README.md), [docs/data-model.md](docs/data-model.md)) trước khi đề xuất hoặc chỉnh sửa.
2. **Tuân thủ phân quyền & Gitflow ([CONTRIBUTING.md](CONTRIBUTING.md)):**
   - Không push trực tiếp vào `main` hoặc `develop`. Tạo branch từ `develop` theo chuẩn `feature/<issue>-<ten-ngan>`, `test/*`, `design/*`, `docs/*`.
   - **1 PR = 1 issue** (gọn, rõ, gắn `Closes #...`), commit theo **Conventional Commits** (`feat(gui): ...`, `fix(metadata): ...`).
   - Không tự ý sửa contract (`protocol.md`, `rbac.md`, `Dfs.Shared` types/interfaces) nếu không phải task của Tân.
   - Không sửa `tests/Dfs.AcceptanceTests` khi làm feature của dev; test fail thì sửa code ứng dụng chứ không nới lỏng test độc lập của Quân.
   - Đổi SQLite schema/op log phải cập nhật [docs/data-model.md](docs/data-model.md) trong cùng PR; quyết định kiến trúc mới phải thêm file vào [docs/adr/](docs/adr/README.md).
3. **Chuẩn code & UI/UX:**
   - Tuân thủ MVVM trong `Dfs.Client.Desktop`: không nhét business logic vào `.axaml.cs` hay DTO trong `Dfs.Shared`.
   - Không hiển thị tham chiếu tài liệu kỹ thuật nội bộ (ví dụ `docs/rbac.md`) trên giao diện người dùng cuối.
   - Không hardcode hoặc commit secret (`TOKEN_KEY`, mật khẩu, file `.env` thật, certificate riêng tư).
4. **Kiểm chứng & an toàn thao tác:**
   - Luôn chạy build và unit tests liên quan sau khi sửa code; chỉ báo "xong" khi có kết quả thực tế từ tool.
   - Khi tạo hoặc sửa bất kỳ file `.md` nào, bắt buộc kiểm tra toàn bộ link tương đối để không làm lỗi job `markdown-links` (`lychee --offline`) trên CI.
   - Không tự ý `commit`, `push`, `merge`, đóng/tạo issue hoặc sửa branch khác nếu người dùng chưa yêu cầu rõ ràng.
