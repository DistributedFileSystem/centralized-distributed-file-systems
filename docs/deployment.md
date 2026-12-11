# Deployment

Cùng một Dockerfile cho cả hai mode; chỉ khác file env. Không có CD: mỗi máy tự build image từ source bằng `--build` (build sẵn một ngày trước demo). Avalonia client luôn chạy native trên laptop, không chạy trong Docker.

| Mode | Ở đâu | Cách chạy | Dùng cho |
| --- | --- | --- | --- |
| Single machine (Stage 1) | 1 laptop | `docker compose -f deploy/docker-compose.yml up --build`: 1 Metadata Server + 5 Data Server, mỗi cái một volume và port | Phát triển, demo nhanh |
| Single machine (Stage 2 HA) | 1 laptop | `docker compose -f deploy/docker-compose.ha.yml --env-file deploy/env/local.example.env up --build`: 3 Metadata node (Raft) + 5 Data Server | Kiểm thử HA, Raft failover, CI |
| LAN cluster | 5 laptop | Mỗi laptop: `docker compose -f deploy/node.yml --env-file deploy/env/laptopN.env up --build` | Integration test, demo cuối |

## Bố trí laptop

Mỗi laptop vừa là storage node vừa là user: mỗi thành viên đăng nhập trên laptop của mình bằng tài khoản riêng.

| Laptop | IP mẫu | Stage 1 | Stage 2 |
| --- | --- | --- | --- |
| 1 | `192.168.10.11` | Metadata Server + Data Server + client | Metadata node + Data Server + client |
| 2 | `192.168.10.12` | Data Server + client | Metadata node + Data Server + client |
| 3 | `192.168.10.13` | Data Server + client | Metadata node + Data Server + client |
| 4 | `192.168.10.14` | Data Server + client | Data Server + client |
| 5 | `192.168.10.15` | Data Server + client | Data Server + client |

## Cấu hình node (environment variables)

| Biến | Ý nghĩa | Ví dụ |
| --- | --- | --- |
| `NODE_ROLE` | `metadata` hoặc `data` | `data` |
| `NODE_ID` | Tên duy nhất của node | `ds-3` |
| `LISTEN_PORT` | Port node lắng nghe | `7001` |
| `ADVERTISE_HOST` | Địa chỉ laptop khác dùng để kết nối tới node (IP LAN của laptop) | `192.168.10.13` |
| `METADATA_ENDPOINTS` | Địa chỉ metadata: stage 1 một, stage 2 ba (phân cách bằng dấu phẩy) | `192.168.10.11:7000` |
| `RAFT_PORT` | Port TCP nội bộ dùng cho Raft RPC giữa các Metadata node (Stage 2) | `7100` |
| `RAFT_PEERS` | Danh sách toàn bộ Metadata peer trong cụm Raft dạng `nodeId=raftHost:raftPort\|clientHost:clientPort`, phân cách bằng dấu phẩy | `m1=metadata-1:7100\|metadata-1:7000,m2=metadata-2:7100\|metadata-2:7000,m3=metadata-3:7100\|metadata-3:7000` |
| `DATA_DIR` | Thư mục (Docker volume) cho SQLite hoặc chunk | `/data` |
| `TOKEN_KEY` | Secret HMAC chung, lấy từ file env, không commit | — |
| `TLS_CERT_PATH` | Đường dẫn tới chứng chỉ server PKCS#12 (`.pfx`) trên Metadata/Data Server | `/certs/node.pfx` |
| `TLS_CERT_PASSWORD` | Mật khẩu của chứng chỉ PKCS#12; cung cấp qua secret/env, không commit | — |
| `TLS_CA_CERT_PATH` | Chứng chỉ CA tin cậy (`.cer`/`.pem`) trên client và mọi server để xác thực hostname/IP của peer | `/certs/ca.cer` |
| `REQUIRE_TLS` | Đặt `true` trên client và mọi Metadata/Data Server trong production; khởi động thất bại nếu thiếu chứng chỉ/CA, không hạ cấp sang TCP thuần | `true` |
| `ADMIN_USER`, `ADMIN_PASSWORD` | Admin đầu tiên, chỉ dùng lần khởi động đầu | — |
| `KEEP_VERSIONS` | Số phiên bản file tối đa được giữ lại | `5` |
| `REPLICATION_FACTOR` | Số Data Server khác nhau giữ mỗi chunk; mặc định `1` cho Stage 1, đặt `3` cho Stage 2 | `3` |
| `ALLOW_SAME_HOST_REPLICAS` | Cho phép đặt nhiều bản sao trên cùng host (chỉ bật cho dev Compose 1 máy; mặc định `false` để mỗi bản sao nằm trên 1 laptop khác nhau) | `false` |
| `SNAPSHOT_INTERVAL_OPS` | Số command giữa các lần snapshot định kỳ (`0` = tắt tự động; shutdown vẫn snapshot nếu có dữ liệu) | `100` |
| `UPLOAD_TIMEOUT_MINUTES` | Thời gian chờ tối đa (phút) trước khi garbage collection huỷ upload dở (`0` = tắt tự động) | `60` |
| `CAPACITY_BYTES` | Giới hạn dung lượng Data Server tính theo byte (`0` = tự động) | `0` |

> **Lỗi hay gặp nhất:** Data Server đăng ký bằng IP nội bộ Docker (ví dụ `172.18.0.3`). Client ở laptop khác không kết nối được. Luôn đặt `ADVERTISE_HOST` = IP LAN của laptop.

Khi bật `REPLICATION_FACTOR=3`, Metadata Server chỉ cấp phát upload nếu có ít nhất ba Data Server đang sống và đủ chỗ cho từng bản sao. Client ghi chunk vào địa chỉ đầu tiên; các Data Server chuyển tiếp theo danh sách `targets` và chỉ xác nhận khi toàn bộ pipeline trả cùng checksum.

Khi triển khai TLS, đặt `TLS_CERT_PATH` và `TLS_CA_CERT_PATH` trên mọi Metadata/Data Server; client desktop hoặc SDK cần `TLS_CA_CERT_PATH`. Chứng chỉ server phải có SAN khớp hostname/IP trong `METADATA_ENDPOINTS` và địa chỉ `ADVERTISE_HOST:PORT`. TLS chạy trước `Hello` trên các kết nối DFS: client ↔ Metadata, client ↔ Data, Data ↔ Metadata, Data ↔ Data và Metadata → Data cho GC. Chứng chỉ CA sai hoặc hostname không khớp làm kết nối thất bại. Nếu không đặt các biến TLS, hệ thống dùng TCP thuần để duy trì môi trường Stage 1; không cấu hình lẫn lộn giữa các node. Việc tạo và mount chứng chỉ cho Compose/LAN thuộc S3-01.

Production: đặt `REQUIRE_TLS=true` trên từng client (kể cả CLI/Desktop) và từng Metadata/Data Server, cùng `TLS_CA_CERT_PATH` ở client và cặp `TLS_CERT_PATH`/`TLS_CA_CERT_PATH` ở server. Cấu hình thiếu làm tiến trình thất bại trước khi gửi `Login`, `CreateUser` hoặc `ResetPassword`; CA sai, SAN sai hoặc chứng chỉ hết hạn làm TLS handshake thất bại, không thử lại bằng TCP thuần. Chế độ dev/Compose có thể để `REQUIRE_TLS=false` để chạy với chứng chỉ tự tạo hoặc TCP thuần. Kênh Raft RPC nội bộ cần bảo vệ ở lớp mạng triển khai riêng.

## Chế độ High Availability (Stage 2 – 3 Metadata node)

Để chạy cụm HA cục bộ gồm **3 Metadata node** (`metadata-1`, `metadata-2`, `metadata-3`, chạy Raft) và **5 Data Server** (`data-1`..`data-5`) trên cùng một máy, dùng file `deploy/docker-compose.ha.yml` (Stage 1 `deploy/docker-compose.yml` vẫn giữ nguyên):

```bash
docker compose -f deploy/docker-compose.ha.yml --env-file deploy/env/local.example.env up --build
```

- Ba Metadata node chia sẻ mạng bridge `dfs-net`, sử dụng `RAFT_PORT=7100` và `RAFT_PEERS` để bầu chọn leader và replicate log; cổng client được publish ra máy host lần lượt là `127.0.0.1:7000`, `127.0.0.1:7010`, `127.0.0.1:7020`.
- Mỗi Metadata node (`metadata-1-data`..`metadata-3-data`) và Data Server (`data-1-data`..`data-5-data`) gắn Docker volume riêng cho `/data`.
- File `deploy/env/local.example.env` để `REPLICATION_FACTOR=1` khi dùng địa chỉ loopback. Để bật ba bản sao, sao chép file env rồi đặt `REPLICATION_FACTOR=3`, `DATA_ADVERTISE_HOST` thành IP LAN của máy host và `BIND_HOST=0.0.0.0`. Cùng một địa chỉ phải truy cập được từ client native và từ các container Data Server; `127.0.0.1` bên trong container chỉ trỏ về chính container đó.
- Để chạy kiểm thử Raft failover tự động (giống job `raft-failover-tests` trên CI):

```bash
set -a && source deploy/env/local.example.env && set +a
bash deploy/scripts/ci-raft-failover.sh
```

- Để chạy kiểm thử failover và replication của 5 Data Server tự động (giống job `dataserver-failover-tests` trên CI — kiểm tra 5 Data Server `Alive`, upload/commit, dừng 1 Data Server giữ chunk, xác nhận `Dead` và đọc từ replica còn sống hoặc fallback 4 Data Server, sau đó khởi động lại để rejoin và verify SHA-256):

```bash
set -a && source deploy/env/local.example.env && set +a
bash deploy/scripts/ci-dataserver-failover.sh
```

Khi chạy kiểm thử trên cụm nhiều máy (LAN cluster / K3s) thay vì Docker Compose cục bộ, có thể tuỳ biến `METADATA_ENDPOINTS`, `DATA_STOP_CMD`, và `DATA_START_CMD`.

## Triển khai LAN cluster (5 laptop)

### 1. Chuẩn bị file env cho từng laptop

Sao chép file mẫu tương ứng (`deploy/env/laptop1.example.env` .. `deploy/env/laptop5.example.env`) sang `deploy/env/laptopN.env` (file `.env` thật đã được `.gitignore` bỏ qua, tuyệt đối không commit):

```bash
# Ví dụ trên Laptop 1 (Metadata + Data)
cp deploy/env/laptop1.example.env deploy/env/laptop1.env

# Ví dụ trên Laptop N (N = 2..5, chỉ chạy Data)
cp deploy/env/laptopN.example.env deploy/env/laptopN.env
```

Chỉnh sửa `deploy/env/laptopN.env`:
- Đặt `ADVERTISE_HOST` đúng IP LAN cố định của laptop đó.
- Đặt `TOKEN_KEY` giống nhau trên cả 5 laptop (và `ADMIN_PASSWORD` trên Laptop 1).

### 2. Mở port firewall

Windows (PowerShell, chạy **Run as Administrator**):

```powershell
.\deploy\scripts\open-firewall.ps1
# Xem trước thay đổi hoặc gỡ rule:
.\deploy\scripts\open-firewall.ps1 -WhatIf
.\deploy\scripts\open-firewall.ps1 -Remove
```

Linux (`ufw`):

```bash
sudo bash deploy/scripts/open-firewall.sh
# Xem trước lệnh hoặc gỡ rule:
bash deploy/scripts/open-firewall.sh --dry-run
sudo bash deploy/scripts/open-firewall.sh --remove
```

### 3. Build tại máy và khởi động node

Mỗi laptop tự build Docker image từ source và khởi động theo profile đã khai báo trong `COMPOSE_PROFILES`:

```bash
docker compose -f deploy/node.yml --env-file deploy/env/laptopN.env up --build
```

### 4. Chạy smoke test kiểm tra kết nối LAN

Từ mỗi laptop, kiểm tra kết nối TCP tới toàn bộ 6 endpoint của Stage 1 (`192.168.10.11:7000` và `192.168.10.11..15:7001`):

Windows (PowerShell):

```powershell
.\deploy\scripts\smoke-test.ps1
```

Linux / macOS:

```bash
bash deploy/scripts/smoke-test.sh
```

Có thể truyền danh sách endpoint tùy chỉnh với `--targets` (Linux) hoặc `-Targets` (Windows). Script trả về exit code `0` khi tất cả endpoint đều `PASS`, ngược lại trả về `1`.

## LAN checklist

- [ ] Dùng router / switch riêng để mạng trường không chặn kết nối giữa các laptop; cả 5 laptop cùng một subnet
- [ ] Gán IP cố định cho mỗi laptop (DHCP reservation trên router) để file env không phải sửa
- [ ] Mở port trên Windows Defender Firewall (`deploy/scripts/open-firewall.ps1`) và `ufw` trên Linux (`deploy/scripts/open-firewall.sh`)
- [ ] Trên Windows (Docker Desktop) publish port bằng `ports:`; không dựa vào host network mode
- [ ] Bật đồng bộ thời gian tự động (token cho phép lệch 2 phút)
- [ ] Trước mỗi buổi, chạy smoke test (`deploy/scripts/smoke-test.ps1` / `deploy/scripts/smoke-test.sh`): từ mỗi laptop kết nối tới port của mọi node
