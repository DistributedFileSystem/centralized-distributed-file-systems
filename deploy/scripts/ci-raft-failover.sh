#!/usr/bin/env bash
set -euo pipefail

# CI Raft failover verification harness for 3-node metadata HA cluster:
#   dfs-metadata-1 -> 127.0.0.1:7000
#   dfs-metadata-2 -> 127.0.0.1:7010
#   dfs-metadata-3 -> 127.0.0.1:7020

ADMIN_USER="${ADMIN_USER:-admin}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:-replace-with-local-dev-admin-password}"
ELECTION_TIMEOUT_SEC="${ELECTION_TIMEOUT_SEC:-45}"
REJOIN_TIMEOUT_SEC="${REJOIN_TIMEOUT_SEC:-45}"

export ADMIN_USER ADMIN_PASSWORD

probe_node() {
  local port="$1"
  python3 - "$port" <<'PY'
import json
import os
import socket
import struct
import sys
import uuid

port = int(sys.argv[1])
user = os.environ["ADMIN_USER"]
password = os.environ["ADMIN_PASSWORD"]

MSG_HELLO = 0x01
MSG_HELLO_RESP = 0x81
MSG_LOGIN = 0x10
MSG_LOGIN_RESP = 0x90
MSG_ERROR = 0xFF

def recv_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError("Connection closed before frame completed")
        buf.extend(chunk)
    return bytes(buf)

def send_frame(sock: socket.socket, msg_type: int, payload: dict) -> None:
    body = json.dumps(payload).encode("utf-8")
    sock.sendall(struct.pack("!IB", len(body), msg_type) + body)

def read_frame(sock: socket.socket) -> tuple[int, dict]:
    header = recv_exact(sock, 5)
    length, msg_type = struct.unpack("!IB", header)
    body = recv_exact(sock, length) if length > 0 else b"{}"
    return msg_type, json.loads(body.decode("utf-8"))

try:
    with socket.create_connection(("127.0.0.1", port), timeout=5.0) as sock:
        sock.settimeout(5.0)
        send_frame(sock, MSG_HELLO, {
            "requestId": str(uuid.uuid4()),
            "protocolVersion": 1,
            "nodeType": "client",
        })
        mtype, payload = read_frame(sock)
        if mtype != MSG_HELLO_RESP:
            print(json.dumps({"state": "error", "detail": f"Hello unexpected 0x{mtype:02X}", "payload": payload}))
            sys.exit(0)

        send_frame(sock, MSG_LOGIN, {
            "requestId": str(uuid.uuid4()),
            "username": user,
            "password": password,
        })
        mtype, payload = read_frame(sock)
        if mtype == MSG_LOGIN_RESP and payload.get("session"):
            print(json.dumps({"state": "leader", "session": payload["session"]}))
        elif mtype == MSG_ERROR and payload.get("code") == "NotLeader":
            leader = (payload.get("details") or {}).get("leader", "")
            print(json.dumps({"state": "follower", "leader": leader}))
        else:
            print(json.dumps({"state": "retry", "type": mtype, "payload": payload}))
except Exception as exc:
    print(json.dumps({"state": "unreachable", "detail": str(exc)}))
PY
}

dfs_command() {
  local port="$1"
  local action="$2"
  local path="${3:-}"
  python3 - "$port" "$action" "$path" <<'PY'
import json
import os
import socket
import struct
import sys
import uuid

port = int(sys.argv[1])
action = sys.argv[2]
target_path = sys.argv[3]
user = os.environ["ADMIN_USER"]
password = os.environ["ADMIN_PASSWORD"]

MSG_HELLO = 0x01
MSG_HELLO_RESP = 0x81
MSG_LOGIN = 0x10
MSG_LOGIN_RESP = 0x90
MSG_STAT = 0x21
MSG_STAT_RESP = 0xA1
MSG_CREATE_FOLDER = 0x23
MSG_CREATE_FOLDER_RESP = 0xA3
MSG_CLUSTER_STATUS = 0x6E
MSG_CLUSTER_STATUS_RESP = 0xEE

def recv_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError("Connection closed before frame completed")
        buf.extend(chunk)
    return bytes(buf)

def send_frame(sock: socket.socket, msg_type: int, payload: dict) -> None:
    body = json.dumps(payload).encode("utf-8")
    sock.sendall(struct.pack("!IB", len(body), msg_type) + body)

def read_frame(sock: socket.socket) -> tuple[int, dict]:
    header = recv_exact(sock, 5)
    length, msg_type = struct.unpack("!IB", header)
    body = recv_exact(sock, length) if length > 0 else b"{}"
    return msg_type, json.loads(body.decode("utf-8"))

with socket.create_connection(("127.0.0.1", port), timeout=10.0) as sock:
    sock.settimeout(10.0)
    send_frame(sock, MSG_HELLO, {
        "requestId": str(uuid.uuid4()),
        "protocolVersion": 1,
        "nodeType": "client",
    })
    mtype, payload = read_frame(sock)
    if mtype != MSG_HELLO_RESP:
        raise RuntimeError(f"Hello failed: 0x{mtype:02X} {payload}")

    send_frame(sock, MSG_LOGIN, {
        "requestId": str(uuid.uuid4()),
        "username": user,
        "password": password,
    })
    mtype, payload = read_frame(sock)
    if mtype != MSG_LOGIN_RESP or not payload.get("session"):
        raise RuntimeError(f"Login failed: 0x{mtype:02X} {payload}")
    session = payload["session"]

    if action == "cluster_status":
        send_frame(sock, MSG_CLUSTER_STATUS, {
            "requestId": str(uuid.uuid4()),
            "session": session,
        })
        mtype, payload = read_frame(sock)
        if mtype != MSG_CLUSTER_STATUS_RESP:
            raise RuntimeError(f"ClusterStatus failed: 0x{mtype:02X} {payload}")
        nodes = payload.get("metadataNodes") or []
        leaders = [n for n in nodes if n.get("role") == "Leader"]
        followers = [n for n in nodes if n.get("role") == "Follower"]
        if len(nodes) != 3 or len(leaders) != 1 or len(followers) != 2:
            raise RuntimeError(
                f"Expected 3 metadataNodes (1 Leader, 2 Followers), got: {nodes}"
            )
        print(json.dumps(nodes))
    elif action == "create_folder":
        send_frame(sock, MSG_CREATE_FOLDER, {
            "requestId": str(uuid.uuid4()),
            "session": session,
            "path": target_path,
        })
        mtype, payload = read_frame(sock)
        if mtype != MSG_CREATE_FOLDER_RESP:
            raise RuntimeError(f"CreateFolder({target_path}) failed: 0x{mtype:02X} {payload}")
        item = payload.get("item") or {}
        if item.get("path") != target_path:
            raise RuntimeError(f"CreateFolder returned unexpected item: {payload}")
        print(json.dumps(item))
    elif action == "stat":
        send_frame(sock, MSG_STAT, {
            "requestId": str(uuid.uuid4()),
            "session": session,
            "path": target_path,
        })
        mtype, payload = read_frame(sock)
        if mtype != MSG_STAT_RESP:
            raise RuntimeError(f"Stat({target_path}) failed: 0x{mtype:02X} {payload}")
        item = payload.get("item") or {}
        if item.get("path") != target_path:
            raise RuntimeError(f"Stat returned unexpected item: {payload}")
        print(json.dumps(item))
    else:
        raise ValueError(f"Unknown action: {action}")
PY
}

NODES=(
  "dfs-metadata-1:7000"
  "dfs-metadata-2:7010"
  "dfs-metadata-3:7020"
)

echo "[1/8] Waiting for initial Raft leader election across dfs-metadata-1..3..."
LEADER_CONTAINER=""
LEADER_PORT=""
deadline=$((SECONDS + ELECTION_TIMEOUT_SEC))

while [ "$SECONDS" -lt "$deadline" ]; do
  leader_count=0
  follower_count=0
  candidate_leader=""
  candidate_port=""

  for entry in "${NODES[@]}"; do
    container="${entry%%:*}"
    port="${entry##*:}"
    result="$(probe_node "$port")"
    state="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("state",""))' "$result")"
    leader_hint="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("leader",""))' "$result")"
    if [ "$state" = "leader" ]; then
      leader_count=$((leader_count + 1))
      candidate_leader="$container"
      candidate_port="$port"
    elif [ "$state" = "follower" ] && [ -n "$leader_hint" ]; then
      follower_count=$((follower_count + 1))
    fi
  done

  if [ "$leader_count" -eq 1 ] && [ "$follower_count" -eq 2 ]; then
    LEADER_CONTAINER="$candidate_leader"
    LEADER_PORT="$candidate_port"
    break
  fi
  sleep 1
done

if [ -z "$LEADER_CONTAINER" ]; then
  echo "ERROR: Timed out waiting for 1 Leader and 2 NotLeader Followers across dfs-metadata-1..3" >&2
  exit 1
fi
echo "Initial leader elected: ${LEADER_CONTAINER} (127.0.0.1:${LEADER_PORT})"

echo "[2/8] Verifying ClusterStatus on ${LEADER_CONTAINER}..."
dfs_command "$LEADER_PORT" cluster_status

echo "[3/8] Creating folder /ci-failover-check on ${LEADER_CONTAINER}..."
dfs_command "$LEADER_PORT" create_folder "/ci-failover-check"

echo "[4/8] Stopping leader container ${LEADER_CONTAINER}..."
docker stop "$LEADER_CONTAINER"

echo "[5/8] Waiting for new leader election among remaining 2 metadata nodes..."
NEW_LEADER_CONTAINER=""
NEW_LEADER_PORT=""
deadline=$((SECONDS + ELECTION_TIMEOUT_SEC))

while [ "$SECONDS" -lt "$deadline" ]; do
  for entry in "${NODES[@]}"; do
    container="${entry%%:*}"
    port="${entry##*:}"
    if [ "$container" = "$LEADER_CONTAINER" ]; then
      continue
    fi
    result="$(probe_node "$port")"
    state="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("state",""))' "$result")"
    if [ "$state" = "leader" ]; then
      NEW_LEADER_CONTAINER="$container"
      NEW_LEADER_PORT="$port"
      break 2
    fi
  done
  sleep 1
done

if [ -z "$NEW_LEADER_CONTAINER" ]; then
  echo "ERROR: Timed out waiting for a new leader after stopping ${LEADER_CONTAINER}" >&2
  exit 1
fi
echo "New leader elected: ${NEW_LEADER_CONTAINER} (127.0.0.1:${NEW_LEADER_PORT})"

echo "[6/8] Verifying /ci-failover-check preserved via Stat on ${NEW_LEADER_CONTAINER}..."
dfs_command "$NEW_LEADER_PORT" stat "/ci-failover-check"

echo "[7/8] Creating folder /ci-post-failover on ${NEW_LEADER_CONTAINER} (2/3 quorum)..."
dfs_command "$NEW_LEADER_PORT" create_folder "/ci-post-failover"

echo "[8/8] Restarting ${LEADER_CONTAINER} and verifying it rejoins as a NotLeader follower..."
docker start "$LEADER_CONTAINER"

expected_leader_addr="${NEW_LEADER_CONTAINER#dfs-}:7000"
rejoined=0
deadline=$((SECONDS + REJOIN_TIMEOUT_SEC))

while [ "$SECONDS" -lt "$deadline" ]; do
  result="$(probe_node "$LEADER_PORT")"
  state="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("state",""))' "$result")"
  leader_hint="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1]).get("leader",""))' "$result")"
  if [ "$state" = "follower" ] && [ "$leader_hint" = "$expected_leader_addr" ]; then
    echo "Rejoined follower ${LEADER_CONTAINER} reports NotLeader -> ${leader_hint}"
    rejoined=1
    break
  fi
  sleep 1
done

if [ "$rejoined" -ne 1 ]; then
  echo "ERROR: ${LEADER_CONTAINER} did not rejoin as follower pointing to ${expected_leader_addr}" >&2
  exit 1
fi

echo "PASS: 3-node Raft failover verification succeeded."
