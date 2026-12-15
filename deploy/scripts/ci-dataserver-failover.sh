#!/usr/bin/env bash
set -euo pipefail

# CI Data Server failover & replication verification harness for 3-node metadata HA
# + 5 Data Server cluster:
#   Default Compose metadata endpoints: 127.0.0.1:7000,127.0.0.1:7010,127.0.0.1:7020
#   Default Compose data containers:    dfs-data-1..dfs-data-5 (ds-1..ds-5)
#
# Override for multi-node LAN / K3s simulation:
#   METADATA_ENDPOINTS="host1:7000,host2:7000,host3:7000"
#   DATA_STOP_CMD='...'   # receives TARGET_NODE_ID, TARGET_ADDRESS, TARGET_CONTAINER in env
#   DATA_START_CMD='...'  # receives TARGET_NODE_ID, TARGET_ADDRESS, TARGET_CONTAINER in env

ADMIN_USER="${ADMIN_USER:-admin}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:-replace-with-local-dev-admin-password}"
METADATA_ENDPOINTS="${METADATA_ENDPOINTS:-127.0.0.1:7000,127.0.0.1:7010,127.0.0.1:7020}"
EXPECTED_DATA_SERVERS="${EXPECTED_DATA_SERVERS:-5}"
ELECTION_TIMEOUT_SEC="${ELECTION_TIMEOUT_SEC:-45}"
HEARTBEAT_TIMEOUT_SEC="${HEARTBEAT_TIMEOUT_SEC:-45}"
REJOIN_TIMEOUT_SEC="${REJOIN_TIMEOUT_SEC:-45}"
DATA_STOP_CMD="${DATA_STOP_CMD:-}"
DATA_START_CMD="${DATA_START_CMD:-}"

export ADMIN_USER METADATA_ENDPOINTS EXPECTED_DATA_SERVERS
export ELECTION_TIMEOUT_SEC HEARTBEAT_TIMEOUT_SEC REJOIN_TIMEOUT_SEC

node_id_to_container() {
  local node_id="$1"
  if [[ "$node_id" == ds-* ]]; then
    echo "dfs-data-${node_id#ds-}"
  else
    echo "$node_id"
  fi
}

validate_node_id() {
  local value="$1"
  if [[ ! "$value" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]*$ ]]; then
    echo "Invalid node_id: $value" >&2
    return 1
  fi
}

validate_container_name() {
  local value="$1"
  if [[ ! "$value" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]*$ ]]; then
    echo "Invalid container name: $value" >&2
    return 1
  fi
}

validate_address() {
  local value="$1"
  if [[ ! "$value" =~ ^[A-Za-z0-9._-]+:[0-9]{1,5}$ ]]; then
    echo "Invalid address: $value" >&2
    return 1
  fi
}

stop_data_server() {
  local node_id="$1"
  local address="$2"
  local container
  validate_node_id "$node_id"
  validate_address "$address"
  container="$(node_id_to_container "$node_id")"
  validate_container_name "$container"
  if [ -n "$DATA_STOP_CMD" ]; then
    TARGET_NODE_ID="$node_id" TARGET_ADDRESS="$address" TARGET_CONTAINER="$container" \
      bash -c "$DATA_STOP_CMD" _ "$node_id" "$address" "$container"
  else
    docker stop -- "$container"
  fi
}

start_data_server() {
  local node_id="$1"
  local address="$2"
  local container
  validate_node_id "$node_id"
  validate_address "$address"
  container="$(node_id_to_container "$node_id")"
  validate_container_name "$container"
  if [ -n "$DATA_START_CMD" ]; then
    TARGET_NODE_ID="$node_id" TARGET_ADDRESS="$address" TARGET_CONTAINER="$container" \
      bash -c "$DATA_START_CMD" _ "$node_id" "$address" "$container"
  else
    docker start -- "$container"
  fi
}

dfs_py() {
  local action="$1"
  shift
  ADMIN_PASSWORD="$ADMIN_PASSWORD" python3 - "$action" "$@" <<'PY'
import hashlib
import json
import os
import socket
import struct
import sys
import time
import uuid

MSG_HELLO = 0x01
MSG_HELLO_RESP = 0x81
MSG_LOGIN = 0x10
MSG_LOGIN_RESP = 0x90
MSG_CREATE_UPLOAD = 0x30
MSG_CREATE_UPLOAD_RESP = 0xB0
MSG_COMMIT_UPLOAD = 0x31
MSG_COMMIT_UPLOAD_RESP = 0xB1
MSG_OPEN = 0x33
MSG_OPEN_RESP = 0xB3
MSG_WRITE_CHUNK = 0x40
MSG_WRITE_CHUNK_RESP = 0xC0
MSG_READ_CHUNK = 0x41
MSG_READ_CHUNK_RESP = 0xC1
MSG_CLUSTER_STATUS = 0x6E
MSG_CLUSTER_STATUS_RESP = 0xEE
MSG_ERROR = 0xFF

MAX_JSON_FRAME_BYTES = 1 * 1024 * 1024
MAX_CHUNK_FRAME_BYTES = 16 * 1024 * 1024
MAX_CHUNK_HEADER_BYTES = 64 * 1024

ADMIN_USER = os.environ["ADMIN_USER"]
ADMIN_PASSWORD = os.environ["ADMIN_PASSWORD"]
ENDPOINTS = [e.strip() for e in os.environ["METADATA_ENDPOINTS"].split(",") if e.strip()]
EXPECTED_DATA_SERVERS = int(os.environ["EXPECTED_DATA_SERVERS"])


def parse_host_port(addr: str) -> tuple[str, int]:
    host, port_s = addr.rsplit(":", 1)
    return host, int(port_s)


def recv_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(min(65536, n - len(buf)))
        if not chunk:
            raise EOFError("Connection closed before frame completed")
        buf.extend(chunk)
    return bytes(buf)


def send_json_frame(sock: socket.socket, msg_type: int, payload: dict) -> None:
    body = json.dumps(payload).encode("utf-8")
    sock.sendall(struct.pack("!IB", len(body), msg_type) + body)


def read_json_frame(sock: socket.socket) -> tuple[int, dict]:
    header = recv_exact(sock, 5)
    length, msg_type = struct.unpack("!IB", header)
    if length > MAX_JSON_FRAME_BYTES:
        raise ValueError(f"JSON frame length {length} exceeds max {MAX_JSON_FRAME_BYTES}")
    body = recv_exact(sock, length) if length > 0 else b"{}"
    obj = json.loads(body.decode("utf-8"))
    if not isinstance(obj, dict):
        raise ValueError(f"Expected JSON object in frame 0x{msg_type:02X}, got {type(obj).__name__}")
    return msg_type, obj


def send_chunk_frame(sock: socket.socket, msg_type: int, header_obj: dict, data: bytes) -> None:
    header_bytes = json.dumps(header_obj).encode("utf-8")
    payload = struct.pack("!I", len(header_bytes)) + header_bytes + data
    sock.sendall(struct.pack("!IB", len(payload), msg_type) + payload)


def read_chunk_frame(sock: socket.socket) -> tuple[int, dict, bytes]:
    frame_hdr = recv_exact(sock, 5)
    length, msg_type = struct.unpack("!IB", frame_hdr)
    if msg_type == MSG_ERROR:
        if length > MAX_JSON_FRAME_BYTES:
            raise ValueError(f"Error frame length {length} exceeds max {MAX_JSON_FRAME_BYTES}")
        payload = recv_exact(sock, length) if length > 0 else b"{}"
        err_obj = json.loads(payload.decode("utf-8"))
        if not isinstance(err_obj, dict):
            raise ValueError(f"Expected JSON object in error frame, got {type(err_obj).__name__}")
        return msg_type, err_obj, b""
    if length > MAX_CHUNK_FRAME_BYTES:
        raise ValueError(f"Chunk frame length {length} exceeds max {MAX_CHUNK_FRAME_BYTES}")
    payload = recv_exact(sock, length)
    if len(payload) < 4:
        raise ValueError(f"Chunk frame payload too short: {len(payload)} bytes")
    hdr_len = struct.unpack("!I", payload[:4])[0]
    if hdr_len > MAX_CHUNK_HEADER_BYTES:
        raise ValueError(f"Chunk header length {hdr_len} exceeds max {MAX_CHUNK_HEADER_BYTES}")
    if 4 + hdr_len > len(payload):
        raise ValueError(f"Chunk header length {hdr_len} exceeds payload length {len(payload)}")
    hdr_obj = json.loads(payload[4 : 4 + hdr_len].decode("utf-8"))
    if not isinstance(hdr_obj, dict):
        raise ValueError(f"Expected JSON object in chunk header, got {type(hdr_obj).__name__}")
    raw_bytes = payload[4 + hdr_len :]
    return msg_type, hdr_obj, raw_bytes


def connect_and_hello(addr: str, timeout: float = 10.0) -> socket.socket:
    host, port = parse_host_port(addr)
    sock = socket.create_connection((host, port), timeout=timeout)
    try:
        sock.settimeout(timeout)
        send_json_frame(
            sock,
            MSG_HELLO,
            {
                "requestId": str(uuid.uuid4()),
                "protocolVersion": 1,
                "nodeType": "client",
            },
        )
        mtype, payload = read_json_frame(sock)
        if mtype != MSG_HELLO_RESP:
            raise RuntimeError(f"Hello failed on {addr}: 0x{mtype:02X} {payload}")
        return sock
    except Exception:
        sock.close()
        raise


def connect_leader_and_login(timeout: float = 10.0) -> tuple[str, socket.socket, str]:
    last_errors = []
    for addr in ENDPOINTS:
        sock = None
        try:
            sock = connect_and_hello(addr, timeout=timeout)
            send_json_frame(
                sock,
                MSG_LOGIN,
                {
                    "requestId": str(uuid.uuid4()),
                    "username": ADMIN_USER,
                    "password": ADMIN_PASSWORD,
                },
            )
            mtype, payload = read_json_frame(sock)
            if mtype == MSG_LOGIN_RESP and payload.get("session"):
                return addr, sock, payload["session"]
            sock.close()
            sock = None
            last_errors.append(f"{addr}: 0x{mtype:02X} {payload}")
        except Exception as exc:
            if sock is not None:
                sock.close()
            last_errors.append(f"{addr}: {exc}")
    raise RuntimeError("No Raft leader available: " + "; ".join(last_errors))


def fetch_cluster_status(sock: socket.socket, session: str) -> dict:
    send_json_frame(
        sock,
        MSG_CLUSTER_STATUS,
        {"requestId": str(uuid.uuid4()), "session": session},
    )
    mtype, payload = read_json_frame(sock)
    if mtype != MSG_CLUSTER_STATUS_RESP:
        raise RuntimeError(f"ClusterStatus failed: 0x{mtype:02X} {payload}")
    return payload


def write_chunk_to_server(
    primary_addr: str,
    chunk_id: str,
    token: str,
    chunk_bytes: bytes,
    targets: list[str] | None,
) -> dict:
    with connect_and_hello(primary_addr, timeout=15.0) as ds_sock:
        header: dict = {
            "requestId": str(uuid.uuid4()),
            "chunkId": chunk_id,
            "token": token,
            "size": len(chunk_bytes),
        }
        if targets:
            header["targets"] = targets
        send_chunk_frame(ds_sock, MSG_WRITE_CHUNK, header, chunk_bytes)
        mtype, resp = read_json_frame(ds_sock)
        if mtype != MSG_WRITE_CHUNK_RESP:
            raise RuntimeError(f"WriteChunk({chunk_id} -> {primary_addr}) failed: 0x{mtype:02X} {resp}")
        expected_sha = hashlib.sha256(chunk_bytes).hexdigest()
        if resp.get("sha256") != expected_sha or resp.get("size") != len(chunk_bytes):
            raise RuntimeError(f"WriteChunk checksum/size mismatch: expected {expected_sha}/{len(chunk_bytes)}, got {resp}")
        return resp


def read_chunk_from_server(addr: str, chunk_id: str, token: str) -> tuple[dict, bytes]:
    with connect_and_hello(addr, timeout=15.0) as ds_sock:
        send_json_frame(
            ds_sock,
            MSG_READ_CHUNK,
            {
                "requestId": str(uuid.uuid4()),
                "chunkId": chunk_id,
                "token": token,
            },
        )
        mtype, hdr, raw = read_chunk_frame(ds_sock)
        if mtype != MSG_READ_CHUNK_RESP:
            raise RuntimeError(f"ReadChunk({chunk_id} <- {addr}) failed: 0x{mtype:02X} {hdr}")
        actual_sha = hashlib.sha256(raw).hexdigest()
        if hdr.get("sha256") and hdr["sha256"] != actual_sha:
            raise RuntimeError(f"ReadChunk SHA-256 mismatch on {addr}: header={hdr['sha256']} actual={actual_sha}")
        return hdr, raw


def upload_and_commit(path: str, payload_bytes: bytes) -> dict:
    expected_sha = hashlib.sha256(payload_bytes).hexdigest()
    leader_addr, sock, session = connect_leader_and_login()
    try:
        send_json_frame(
            sock,
            MSG_CREATE_UPLOAD,
            {
                "requestId": str(uuid.uuid4()),
                "session": session,
                "path": path,
                "size": len(payload_bytes),
                "baseVersion": 0,
            },
        )
        mtype, create_resp = read_json_frame(sock)
        if mtype != MSG_CREATE_UPLOAD_RESP:
            raise RuntimeError(f"CreateUpload({path}) failed: 0x{mtype:02X} {create_resp}")

        upload_id = create_resp["uploadId"]
        chunk_size = int(create_resp["chunkSize"])
        chunks = create_resp["chunks"]
        if not chunks:
            raise RuntimeError(f"CreateUpload({path}) returned no chunks: {create_resp}")

        checksums = []
        chunk_records = []
        for ch in chunks:
            idx = int(ch["index"])
            chunk_id = ch["chunkId"]
            servers = list(ch["servers"])
            token = ch["token"]
            if not servers:
                raise RuntimeError(f"Chunk {chunk_id} has no assigned servers")

            start = idx * chunk_size
            end = min(start + chunk_size, len(payload_bytes))
            chunk_bytes = payload_bytes[start:end]
            targets = servers[1:] if len(servers) >= 2 else None
            wresp = write_chunk_to_server(servers[0], chunk_id, token, chunk_bytes, targets)
            checksums.append(
                {
                    "chunkId": chunk_id,
                    "size": len(chunk_bytes),
                    "sha256": wresp["sha256"],
                }
            )
            chunk_records.append(
                {
                    "index": idx,
                    "chunkId": chunk_id,
                    "servers": servers,
                    "replicaCount": len(servers),
                    "sha256": wresp["sha256"],
                }
            )

        send_json_frame(
            sock,
            MSG_COMMIT_UPLOAD,
            {
                "requestId": str(uuid.uuid4()),
                "session": session,
                "uploadId": upload_id,
                "checksums": checksums,
            },
        )
        mtype, commit_resp = read_json_frame(sock)
        if mtype != MSG_COMMIT_UPLOAD_RESP:
            raise RuntimeError(f"CommitUpload({path}) failed: 0x{mtype:02X} {commit_resp}")

        return {
            "leader": leader_addr,
            "path": path,
            "size": len(payload_bytes),
            "sha256": expected_sha,
            "version": commit_resp.get("version"),
            "chunks": chunk_records,
        }
    finally:
        sock.close()


def open_and_download(path: str, expected_sha: str, excluded_addr: str | None = None) -> dict:
    leader_addr, sock, session = connect_leader_and_login()
    try:
        send_json_frame(
            sock,
            MSG_OPEN,
            {
                "requestId": str(uuid.uuid4()),
                "session": session,
                "path": path,
                "version": 0,
            },
        )
        mtype, open_resp = read_json_frame(sock)
        if mtype != MSG_OPEN_RESP:
            raise RuntimeError(f"Open({path}) failed: 0x{mtype:02X} {open_resp}")

        chunks = sorted(open_resp["chunks"], key=lambda c: int(c["index"]))
        buf = bytearray()
        used_servers = []
        for ch in chunks:
            servers = list(ch["servers"])
            if excluded_addr:
                candidates = [s for s in servers if s != excluded_addr]
                if not candidates:
                    raise RuntimeError(
                        f"Open({path}) returned no surviving replica other than stopped {excluded_addr}: {servers}"
                    )
            else:
                candidates = servers
            last_err = None
            raw = None
            chosen = None
            for srv in candidates:
                try:
                    _, raw = read_chunk_from_server(srv, ch["chunkId"], ch["token"])
                    chosen = srv
                    break
                except Exception as exc:
                    last_err = exc
            if raw is None:
                raise RuntimeError(f"Failed to read chunk {ch['chunkId']} from {candidates}: {last_err}")
            buf.extend(raw)
            used_servers.append(chosen)

        actual_sha = hashlib.sha256(bytes(buf)).hexdigest()
        if actual_sha != expected_sha:
            raise RuntimeError(f"Downloaded SHA-256 mismatch for {path}: expected {expected_sha}, got {actual_sha}")
        return {
            "leader": leader_addr,
            "path": path,
            "size": len(buf),
            "sha256": actual_sha,
            "serversUsed": used_servers,
        }
    finally:
        sock.close()


def open_expect_unavailable(path: str) -> dict:
    leader_addr, sock, session = connect_leader_and_login()
    try:
        send_json_frame(
            sock,
            MSG_OPEN,
            {
                "requestId": str(uuid.uuid4()),
                "session": session,
                "path": path,
                "version": 0,
            },
        )
        mtype, payload = read_json_frame(sock)
        if mtype != MSG_ERROR or payload.get("code") != "Unavailable":
            raise RuntimeError(
                f"Expected Error(Unavailable) on Open({path}) while sole replica is Dead, got 0x{mtype:02X} {payload}"
            )
        return {"leader": leader_addr, "path": path, "error": payload}
    finally:
        sock.close()


action = sys.argv[1]

if action == "wait_initial":
    timeout_sec = int(os.environ["ELECTION_TIMEOUT_SEC"])
    deadline = time.monotonic() + timeout_sec
    last_state = None
    while time.monotonic() < deadline:
        try:
            leader_addr, sock, session = connect_leader_and_login(timeout=5.0)
            try:
                status = fetch_cluster_status(sock, session)
            finally:
                sock.close()
            data_servers = status.get("dataServers") or []
            alive = [ds for ds in data_servers if ds.get("status") == "Alive"]
            last_state = {"leader": leader_addr, "aliveCount": len(alive), "dataServers": data_servers}
            if len(alive) == EXPECTED_DATA_SERVERS:
                print(json.dumps({"leader": leader_addr, "dataServers": alive}))
                sys.exit(0)
        except Exception as exc:
            last_state = {"error": str(exc)}
        time.sleep(1.0)
    raise RuntimeError(f"Timed out waiting for leader + {EXPECTED_DATA_SERVERS} Alive Data Servers: {last_state}")

elif action == "verify_client_data_endpoints":
    timeout_sec = int(os.environ["HEARTBEAT_TIMEOUT_SEC"])
    deadline = time.monotonic() + timeout_sec
    last_error = None
    verified = []
    while time.monotonic() < deadline:
        try:
            _, sock, session = connect_leader_and_login(timeout=5.0)
            try:
                status = fetch_cluster_status(sock, session)
            finally:
                sock.close()
            alive = [ds for ds in (status.get("dataServers") or []) if ds.get("status") == "Alive"]
            if len(alive) < EXPECTED_DATA_SERVERS:
                last_error = f"Expected {EXPECTED_DATA_SERVERS} Alive Data Servers, got {len(alive)}"
                time.sleep(1.0)
                continue

            verified = []
            for ds in alive:
                addr = ds.get("address", "")
                if not addr:
                    raise RuntimeError(f"Data Server {ds.get('nodeId')} has empty address")
                with connect_and_hello(addr, timeout=5.0):
                    pass
                verified.append({"nodeId": ds["nodeId"], "address": addr})
            print(json.dumps({"verifiedEndpoints": verified}))
            sys.exit(0)
        except Exception as exc:
            last_error = str(exc)
        time.sleep(1.0)
    raise RuntimeError(f"Data Server endpoints did not pass client Hello readiness check: {last_error}")

elif action == "verify_single_client_endpoint":
    target_addr = sys.argv[2]
    timeout_sec = int(os.environ["REJOIN_TIMEOUT_SEC"])
    deadline = time.monotonic() + timeout_sec
    last_error = None
    while time.monotonic() < deadline:
        try:
            with connect_and_hello(target_addr, timeout=5.0):
                print(json.dumps({"verifiedEndpoint": target_addr}))
                sys.exit(0)
        except Exception as exc:
            last_error = str(exc)
        time.sleep(1.0)
    raise RuntimeError(f"Data Server endpoint {target_addr} failed client Hello readiness check: {last_error}")

elif action == "upload_initial":
    path = sys.argv[2]
    data = (b"DFS-S2-01-INITIAL-DATA-BLOCK-" * 4096)
    upload_info = upload_and_commit(path, data)
    dl_info = open_and_download(path, upload_info["sha256"])

    _, sock, session = connect_leader_and_login()
    try:
        status = fetch_cluster_status(sock, session)
    finally:
        sock.close()

    first_chunk = upload_info["chunks"][0]
    target_addr = first_chunk["servers"][0]
    ds_by_addr = {ds["address"]: ds for ds in (status.get("dataServers") or [])}
    if target_addr not in ds_by_addr:
        raise RuntimeError(f"Could not map chunk server address {target_addr} to dataServers: {ds_by_addr}")
    target_ds = ds_by_addr[target_addr]

    print(
        json.dumps(
            {
                "upload": upload_info,
                "initialDownload": dl_info,
                "targetNodeId": target_ds["nodeId"],
                "targetAddress": target_addr,
                "replicaCount": first_chunk["replicaCount"],
            }
        )
    )

elif action == "wait_dead":
    target_node_id = sys.argv[2]
    timeout_sec = int(os.environ["HEARTBEAT_TIMEOUT_SEC"])
    deadline = time.monotonic() + timeout_sec
    expected_alive = EXPECTED_DATA_SERVERS - 1
    last_state = None
    while time.monotonic() < deadline:
        try:
            leader_addr, sock, session = connect_leader_and_login(timeout=5.0)
            try:
                status = fetch_cluster_status(sock, session)
            finally:
                sock.close()
            data_servers = status.get("dataServers") or []
            alive = [ds for ds in data_servers if ds.get("status") == "Alive"]
            target = next((ds for ds in data_servers if ds.get("nodeId") == target_node_id), None)
            last_state = {"leader": leader_addr, "target": target, "aliveCount": len(alive)}
            if target and target.get("status") == "Dead" and len(alive) == expected_alive:
                print(json.dumps({"leader": leader_addr, "target": target, "aliveCount": len(alive)}))
                sys.exit(0)
        except Exception as exc:
            last_state = {"error": str(exc)}
        time.sleep(1.0)
    raise RuntimeError(
        f"Timed out waiting for {target_node_id} to become Dead with {expected_alive} Alive Data Servers: {last_state}"
    )

elif action == "verify_degraded":
    initial_path = sys.argv[2]
    initial_sha = sys.argv[3]
    replica_count = int(sys.argv[4])
    stopped_addr = sys.argv[5]

    if replica_count >= 2:
        dl = open_and_download(initial_path, initial_sha, excluded_addr=stopped_addr)
        print(json.dumps({"mode": "replicated", "replicaCount": replica_count, "download": dl}))
    elif replica_count == 1:
        unavail = open_expect_unavailable(initial_path)
        degraded_path = "/ci-ds-failover-degraded.bin"
        degraded_data = (b"DFS-S2-01-DEGRADED-4ALIVE-DATA-" * 2048)
        up = upload_and_commit(degraded_path, degraded_data)
        dl = open_and_download(degraded_path, up["sha256"], excluded_addr=stopped_addr)
        print(
            json.dumps(
                {
                    "mode": "single-replica",
                    "replicaCount": replica_count,
                    "affectedFileOpen": unavail,
                    "newFileUpload": up,
                    "newFileDownload": dl,
                }
            )
        )
    else:
        raise RuntimeError(f"Unexpected replica_count: {replica_count}")

elif action == "wait_rejoin_and_verify":
    target_node_id = sys.argv[2]
    initial_path = sys.argv[3]
    initial_sha = sys.argv[4]
    timeout_sec = int(os.environ["REJOIN_TIMEOUT_SEC"])
    deadline = time.monotonic() + timeout_sec
    last_state = None
    rejoined = False
    while time.monotonic() < deadline:
        try:
            leader_addr, sock, session = connect_leader_and_login(timeout=5.0)
            try:
                status = fetch_cluster_status(sock, session)
            finally:
                sock.close()
            data_servers = status.get("dataServers") or []
            alive = [ds for ds in data_servers if ds.get("status") == "Alive"]
            target = next((ds for ds in data_servers if ds.get("nodeId") == target_node_id), None)
            last_state = {"leader": leader_addr, "target": target, "aliveCount": len(alive)}
            if target and target.get("status") == "Alive" and len(alive) == EXPECTED_DATA_SERVERS:
                rejoined = True
                break
        except Exception as exc:
            last_state = {"error": str(exc)}
        time.sleep(1.0)
    if not rejoined:
        raise RuntimeError(
            f"Timed out waiting for {target_node_id} to rejoin as Alive ({EXPECTED_DATA_SERVERS} Alive total): {last_state}"
        )

    dl = None
    dl_err = None
    dl_deadline = time.monotonic() + 15.0
    while time.monotonic() < dl_deadline:
        try:
            dl = open_and_download(initial_path, initial_sha)
            break
        except Exception as exc:
            dl_err = exc
            time.sleep(1.0)
    if dl is None:
        raise RuntimeError(f"Original file {initial_path} could not be downloaded after rejoin: {dl_err}")
    print(json.dumps({"rejoined": last_state, "postRejoinDownload": dl}))

else:
    raise ValueError(f"Unknown action: {action}")
PY
}

echo "[1/6] Waiting for Raft leader + ${EXPECTED_DATA_SERVERS} Alive Data Servers..."
INITIAL_CLUSTER_JSON="$(dfs_py wait_initial)"
echo "$INITIAL_CLUSTER_JSON"

verify_peer_replication_endpoints() {
  local endpoints_json="$1"
  local only_target_node_id="${2:-}"
  local only_target_addr="${3:-}"

  if [ -n "$DATA_STOP_CMD" ]; then
    return 0
  fi

  local pairs
  pairs="$(python3 - "$endpoints_json" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
for ds in data.get("dataServers") or []:
    print(f"{ds['nodeId']}|{ds['address']}")
PY
)"

  local -a node_ids=()
  local -a node_addrs=()
  while IFS='|' read -r nid addr; do
    [ -n "$nid" ] || continue
    validate_node_id "$nid"
    validate_address "$addr"
    node_ids+=("$nid")
    node_addrs+=("$addr")
  done <<< "$pairs"

  local i j src_id src_container dst_id dst_addr
  for i in "${!node_ids[@]}"; do
    src_id="${node_ids[$i]}"
    src_container="$(node_id_to_container "$src_id")"
    validate_container_name "$src_container"

    local -a targets=()
    for j in "${!node_ids[@]}"; do
      if [ "$i" -eq "$j" ]; then
        continue
      fi
      dst_id="${node_ids[$j]}"
      dst_addr="${node_addrs[$j]}"
      if [ -n "$only_target_node_id" ] && [ "$dst_id" != "$only_target_node_id" ] && [ "$src_id" != "$only_target_node_id" ]; then
        continue
      fi
      if [ -n "$only_target_addr" ] && [ "$dst_addr" != "$only_target_addr" ] && [ "$src_id" != "$only_target_node_id" ]; then
        continue
      fi
      targets+=("$dst_addr")
    done

    if [ "${#targets[@]}" -eq 0 ]; then
      continue
    fi

    local deadline=$((SECONDS + HEARTBEAT_TIMEOUT_SEC))
    local ok=0
    local last_err=""
    while [ "$SECONDS" -lt "$deadline" ]; do
      if last_err="$(docker exec "$src_container" bash -c '
        set -euo pipefail
        for addr in "$@"; do
          host="${addr%:*}"
          port="${addr##*:}"
          timeout 3 bash -c "exec 3<>/dev/tcp/${host}/${port}"
        done
      ' _ "${targets[@]}" 2>&1)"; then
        ok=1
        break
      fi
      sleep 1
    done

    if [ "$ok" -ne 1 ]; then
      echo "ERROR: Replication endpoint readiness check failed from ${src_container} (${src_id}) to [${targets[*]}]: ${last_err}" >&2
      echo "Hint: When running Data Servers in Docker Compose with REPLICATION_FACTOR>1, BIND_HOST must be 0.0.0.0 and DATA_ADVERTISE_HOST must be a host-routable IP (not 127.0.0.1)." >&2
      return 1
    fi
  done
}

echo "[1b/6] Verifying client Hello & container-to-container replication endpoint reachability..."
dfs_py verify_client_data_endpoints
verify_peer_replication_endpoints "$INITIAL_CLUSTER_JSON"

INITIAL_PATH="/ci-ds-failover-initial.bin"
echo "[2/6] Uploading & verifying initial file ${INITIAL_PATH}..."
UPLOAD_JSON="$(dfs_py upload_initial "$INITIAL_PATH")"
echo "$UPLOAD_JSON"

TARGET_NODE_ID="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1])["targetNodeId"])' "$UPLOAD_JSON")"
TARGET_ADDRESS="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1])["targetAddress"])' "$UPLOAD_JSON")"
REPLICA_COUNT="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1])["replicaCount"])' "$UPLOAD_JSON")"
INITIAL_SHA256="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1])["upload"]["sha256"])' "$UPLOAD_JSON")"

echo "[3/6] Stopping Data Server ${TARGET_NODE_ID} (${TARGET_ADDRESS}), replicaCount=${REPLICA_COUNT}..."
stop_data_server "$TARGET_NODE_ID" "$TARGET_ADDRESS"

echo "[4/6] Waiting for leader ClusterStatus to mark ${TARGET_NODE_ID} Dead ($((EXPECTED_DATA_SERVERS - 1)) Alive remaining)..."
DEAD_JSON="$(dfs_py wait_dead "$TARGET_NODE_ID")"
echo "$DEAD_JSON"

echo "[5/6] Running adaptive failover verification (replicaCount=${REPLICA_COUNT})..."
DEGRADED_JSON="$(dfs_py verify_degraded "$INITIAL_PATH" "$INITIAL_SHA256" "$REPLICA_COUNT" "$TARGET_ADDRESS")"
echo "$DEGRADED_JSON"

echo "[6/6] Restarting ${TARGET_NODE_ID} (${TARGET_ADDRESS}) and verifying rejoin + original file integrity..."
start_data_server "$TARGET_NODE_ID" "$TARGET_ADDRESS"
dfs_py verify_single_client_endpoint "$TARGET_ADDRESS"
verify_peer_replication_endpoints "$INITIAL_CLUSTER_JSON" "$TARGET_NODE_ID" "$TARGET_ADDRESS"
REJOIN_JSON="$(dfs_py wait_rejoin_and_verify "$TARGET_NODE_ID" "$INITIAL_PATH" "$INITIAL_SHA256")"
echo "$REJOIN_JSON"

echo "PASS: Data Server failover and replication verification succeeded."
