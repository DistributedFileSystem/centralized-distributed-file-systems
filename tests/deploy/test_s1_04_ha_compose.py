"""Tests for Issue #49 ([S1-04] Compose + CI test for 3-node metadata Raft HA cluster).

Standard-library unittest suite covering:
1. deploy/docker-compose.ha.yml topology (3 metadata + 5 data nodes, Raft config, volumes, healthchecks, dfs-net)
   while preserving Stage 1 deploy/docker-compose.yml compatibility.
2. deploy/scripts/ci-raft-failover.sh failover verification harness.
3. .github/workflows/build.yml raft-failover-tests CI job.
4. docs/deployment.md documentation for docker-compose.ha.yml, RAFT_PORT, and RAFT_PEERS.
"""

from __future__ import annotations

import re
import unittest
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
DEPLOY_DIR = REPO_ROOT / "deploy"
STAGE1_COMPOSE = DEPLOY_DIR / "docker-compose.yml"
HA_COMPOSE = DEPLOY_DIR / "docker-compose.ha.yml"
FAILOVER_SCRIPT = DEPLOY_DIR / "scripts" / "ci-raft-failover.sh"
BUILD_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "build.yml"
DEPLOYMENT_DOC = REPO_ROOT / "docs" / "deployment.md"

METADATA_SERVICES = [
    ("metadata-1", "dfs-metadata-1", "m1", "metadata-1-data"),
    ("metadata-2", "dfs-metadata-2", "m2", "metadata-2-data"),
    ("metadata-3", "dfs-metadata-3", "m3", "metadata-3-data"),
]

DATA_SERVICES = [
    (f"data-{i}", f"dfs-data-{i}", f"ds-{i}", f"data-{i}-data")
    for i in range(1, 6)
]

EXPECTED_RAFT_PEERS = (
    "m1=metadata-1:7100|metadata-1:7000,"
    "m2=metadata-2:7100|metadata-2:7000,"
    "m3=metadata-3:7100|metadata-3:7000"
)

EXPECTED_METADATA_ENDPOINTS = (
    "metadata-1:7000",
    "metadata-2:7000",
    "metadata-3:7000",
)


def _strip_yaml_comment(line: str) -> str:
    """Remove trailing YAML comments outside single/double quotes."""
    in_single = False
    in_double = False
    for idx, ch in enumerate(line):
        if ch == "'" and not in_double:
            in_single = not in_single
        elif ch == '"' and not in_single:
            in_double = not in_double
        elif ch == "#" and not in_single and not in_double:
            if idx == 0 or line[idx - 1].isspace():
                return line[:idx].rstrip()
    return line.rstrip()


def _parse_yaml_scalar(raw: str) -> Any:
    val = raw.strip()
    if val == "":
        return None
    if val.startswith("[") and val.endswith("]"):
        inner = val[1:-1].strip()
        if not inner:
            return []
        items: list[Any] = []
        current: list[str] = []
        in_s = False
        in_d = False
        for ch in inner:
            if ch == "'" and not in_d:
                in_s = not in_s
                current.append(ch)
            elif ch == '"' and not in_s:
                in_d = not in_d
                current.append(ch)
            elif ch == "," and not in_s and not in_d:
                items.append(_parse_yaml_scalar("".join(current)))
                current = []
            else:
                current.append(ch)
        if current:
            items.append(_parse_yaml_scalar("".join(current)))
        return items
    if (val.startswith('"') and val.endswith('"')) or (
        val.startswith("'") and val.endswith("'")
    ):
        return val[1:-1]
    if val.lower() == "true":
        return True
    if val.lower() == "false":
        return False
    return val


def _split_key_value(line: str) -> tuple[str, str]:
    in_single = False
    in_double = False
    for idx, ch in enumerate(line):
        if ch == "'" and not in_double:
            in_single = not in_single
        elif ch == '"' and not in_single:
            in_double = not in_double
        elif ch == ":" and not in_single and not in_double:
            if idx + 1 == len(line) or line[idx + 1].isspace():
                return line[:idx].strip(), line[idx + 1 :].strip()
    raise ValueError(f"Expected YAML key: value pair, got: {line!r}")


def _simple_yaml_load(text: str) -> dict[str, Any]:
    """Minimal stdlib YAML loader for Docker Compose files (mappings, lists, anchors/merges)."""
    raw_lines: list[tuple[int, str]] = []
    for raw_line in text.splitlines():
        cleaned = _strip_yaml_comment(raw_line)
        if not cleaned.strip():
            continue
        indent = len(cleaned) - len(cleaned.lstrip(" "))
        raw_lines.append((indent, cleaned.strip()))

    anchors: dict[str, Any] = {}

    def parse_block(idx: int, base_indent: int) -> tuple[Any, int]:
        if idx >= len(raw_lines):
            return {}, idx
        _, content = raw_lines[idx]
        if content.startswith("- ") or content == "-":
            result_list: list[Any] = []
            while idx < len(raw_lines):
                c_indent, c_content = raw_lines[idx]
                if c_indent < base_indent:
                    break
                if c_indent > base_indent or not (
                    c_content.startswith("- ") or c_content == "-"
                ):
                    break
                item_text = c_content[2:].strip() if c_content.startswith("- ") else ""
                idx += 1
                if not item_text:
                    if idx < len(raw_lines) and raw_lines[idx][0] > c_indent:
                        nested, idx = parse_block(idx, raw_lines[idx][0])
                        result_list.append(nested)
                    else:
                        result_list.append(None)
                else:
                    result_list.append(_parse_yaml_scalar(item_text))
            return result_list, idx

        result_dict: dict[str, Any] = {}
        while idx < len(raw_lines):
            c_indent, c_content = raw_lines[idx]
            if c_indent < base_indent:
                break
            if c_indent > base_indent:
                break
            if c_content.startswith("- ") or c_content == "-":
                break

            key, rest = _split_key_value(c_content)
            idx += 1

            anchor_name: str | None = None
            if rest.startswith("&"):
                parts = rest.split(None, 1)
                anchor_name = parts[0][1:]
                rest = parts[1] if len(parts) > 1 else ""

            if key == "<<":
                aliases = (
                    [a.strip().lstrip("*") for a in rest[1:-1].split(",")]
                    if rest.startswith("[") and rest.endswith("]")
                    else [rest.lstrip("*").strip()]
                )
                for alias in aliases:
                    merged = anchors.get(alias)
                    if isinstance(merged, dict):
                        for mk, mv in merged.items():
                            if mk not in result_dict:
                                result_dict[mk] = mv
                continue

            if rest == "":
                if idx < len(raw_lines) and raw_lines[idx][0] > c_indent:
                    value, idx = parse_block(idx, raw_lines[idx][0])
                else:
                    value = None
            elif rest.startswith("*"):
                value = anchors.get(rest[1:].strip())
            else:
                value = _parse_yaml_scalar(rest)

            if anchor_name is not None:
                anchors[anchor_name] = value
            result_dict[key] = value

        return result_dict, idx

    parsed, _ = parse_block(0, raw_lines[0][0] if raw_lines else 0)
    if not isinstance(parsed, dict):
        raise ValueError("Expected top-level YAML mapping")
    return parsed


def _env_to_dict(env: Any) -> dict[str, str]:
    """Normalize Compose environment mapping or KEY=VALUE list into a dict."""
    if isinstance(env, dict):
        return {str(k): "" if v is None else str(v) for k, v in env.items()}
    if isinstance(env, list):
        out: dict[str, str] = {}
        for item in env:
            text = str(item)
            if "=" in text:
                k, v = text.split("=", 1)
                out[k.strip()] = v.strip()
            else:
                out[text.strip()] = ""
        return out
    return {}


def _extract_workflow_job(workflow_text: str, job_name: str) -> str | None:
    """Return the raw YAML block for a top-level job under `jobs:`."""
    lines = workflow_text.splitlines()
    in_jobs = False
    job_lines: list[str] = []
    capturing = False
    target_header = f"  {job_name}:"

    for line in lines:
        if not in_jobs:
            if line.strip() == "jobs:" and not line.startswith(" "):
                in_jobs = True
            continue

        if line and not line.startswith(" ") and not line.lstrip().startswith("#"):
            break

        if not capturing:
            if line.startswith(target_header):
                capturing = True
                job_lines.append(line)
        else:
            if re.match(r"^  [A-Za-z0-9_-]+:\s*$", line):
                break
            job_lines.append(line)

    return "\n".join(job_lines) if job_lines else None


class TestS104HaCompose(unittest.TestCase):
    """AC-1: 3-metadata + 5-data Compose HA topology while keeping Stage 1 Compose intact."""

    def test_stage1_compose_preserved(self) -> None:
        self.assertTrue(
            STAGE1_COMPOSE.is_file(),
            f"Stage 1 compose file must remain intact at {STAGE1_COMPOSE}",
        )
        stage1 = _simple_yaml_load(STAGE1_COMPOSE.read_text(encoding="utf-8"))
        services = stage1.get("services", {})
        self.assertIn("metadata", services)
        self.assertEqual(services["metadata"].get("container_name"), "dfs-metadata")

    def test_ha_compose_file_exists(self) -> None:
        self.assertTrue(
            HA_COMPOSE.is_file(),
            f"Missing HA compose file: {HA_COMPOSE}",
        )

    def _load_ha_compose(self) -> dict[str, Any]:
        self.assertTrue(HA_COMPOSE.is_file(), f"Missing HA compose file: {HA_COMPOSE}")
        return _simple_yaml_load(HA_COMPOSE.read_text(encoding="utf-8"))

    def test_ha_compose_metadata_services(self) -> None:
        compose = self._load_ha_compose()
        services = compose.get("services", {})
        top_volumes = compose.get("volumes", {}) or {}
        seen_node_ids: set[str] = set()

        for svc_name, container_name, node_id, volume_name in METADATA_SERVICES:
            with self.subTest(service=svc_name):
                self.assertIn(svc_name, services, f"Missing metadata service {svc_name}")
                svc = services[svc_name]
                self.assertEqual(svc.get("container_name"), container_name)

                env = _env_to_dict(svc.get("environment"))
                self.assertEqual(env.get("NODE_ROLE"), "metadata")
                self.assertEqual(env.get("NODE_ID"), node_id)
                seen_node_ids.add(env.get("NODE_ID", ""))
                self.assertEqual(str(env.get("RAFT_PORT")), "7100")

                raft_peers = env.get("RAFT_PEERS", "")
                self.assertIn(
                    EXPECTED_RAFT_PEERS,
                    raft_peers,
                    f"{svc_name} RAFT_PEERS must reference all 3 metadata nodes",
                )

                metadata_endpoints = env.get("METADATA_ENDPOINTS", "")
                for endpoint in EXPECTED_METADATA_ENDPOINTS:
                    self.assertIn(
                        endpoint,
                        metadata_endpoints,
                        f"{svc_name} METADATA_ENDPOINTS missing {endpoint}",
                    )

                svc_volumes = svc.get("volumes") or []
                self.assertTrue(
                    any(str(v).startswith(f"{volume_name}:") for v in svc_volumes),
                    f"{svc_name} must mount dedicated volume {volume_name}",
                )
                self.assertIn(
                    volume_name,
                    top_volumes,
                    f"Top-level volumes must declare {volume_name}",
                )

                healthcheck = svc.get("healthcheck")
                self.assertIsInstance(
                    healthcheck,
                    dict,
                    f"{svc_name} must define a healthcheck",
                )
                self.assertTrue(
                    healthcheck.get("test"),
                    f"{svc_name} healthcheck must define a test command",
                )

        self.assertEqual(len(seen_node_ids), 3, "Metadata NODE_IDs must be unique")

    def test_ha_compose_data_services(self) -> None:
        compose = self._load_ha_compose()
        services = compose.get("services", {})
        top_volumes = compose.get("volumes", {}) or {}
        seen_node_ids: set[str] = set()

        for svc_name, container_name, node_id, volume_name in DATA_SERVICES:
            with self.subTest(service=svc_name):
                self.assertIn(svc_name, services, f"Missing data service {svc_name}")
                svc = services[svc_name]
                self.assertEqual(svc.get("container_name"), container_name)

                env = _env_to_dict(svc.get("environment"))
                self.assertEqual(env.get("NODE_ROLE"), "data")
                self.assertEqual(env.get("NODE_ID"), node_id)
                seen_node_ids.add(env.get("NODE_ID", ""))

                metadata_endpoints = env.get("METADATA_ENDPOINTS", "")
                for endpoint in EXPECTED_METADATA_ENDPOINTS:
                    self.assertIn(
                        endpoint,
                        metadata_endpoints,
                        f"{svc_name} METADATA_ENDPOINTS missing {endpoint}",
                    )

                svc_volumes = svc.get("volumes") or []
                self.assertTrue(
                    any(str(v).startswith(f"{volume_name}:") for v in svc_volumes),
                    f"{svc_name} must mount dedicated volume {volume_name}",
                )
                self.assertIn(
                    volume_name,
                    top_volumes,
                    f"Top-level volumes must declare {volume_name}",
                )

        self.assertEqual(len(seen_node_ids), 5, "Data NODE_IDs must be unique")

    def test_ha_compose_shared_bridge_network(self) -> None:
        compose = self._load_ha_compose()
        networks = compose.get("networks", {}) or {}
        self.assertIn("dfs-net", networks, "Top-level networks must declare dfs-net")
        dfs_net = networks["dfs-net"]
        self.assertIsInstance(dfs_net, dict)
        self.assertEqual(dfs_net.get("driver"), "bridge")

        services = compose.get("services", {})
        all_service_names = [s[0] for s in METADATA_SERVICES] + [
            s[0] for s in DATA_SERVICES
        ]
        for svc_name in all_service_names:
            with self.subTest(service=svc_name):
                svc = services.get(svc_name, {})
                svc_networks = svc.get("networks")
                if isinstance(svc_networks, list):
                    self.assertIn("dfs-net", svc_networks)
                elif isinstance(svc_networks, dict):
                    self.assertIn("dfs-net", svc_networks)
                else:
                    self.fail(f"{svc_name} must attach to dfs-net network")


class TestS104FailoverHarness(unittest.TestCase):
    """AC-2: Failover verification script deploy/scripts/ci-raft-failover.sh."""

    def test_failover_script_exists_and_covers_raft_failover_flow(self) -> None:
        self.assertTrue(
            FAILOVER_SCRIPT.is_file(),
            f"Missing Raft failover verification script: {FAILOVER_SCRIPT}",
        )
        content = FAILOVER_SCRIPT.read_text(encoding="utf-8")

        self.assertTrue(
            content.startswith("#!/"),
            "ci-raft-failover.sh must start with a shebang",
        )
        self.assertRegex(
            content,
            r"set\s+-[a-zA-Z]*e",
            "ci-raft-failover.sh must enable fail-fast (set -e / set -euo pipefail)",
        )
        self.assertIn(
            "NotLeader",
            content,
            "ci-raft-failover.sh must verify followers return NotLeader",
        )
        self.assertRegex(
            content,
            r"docker\s+stop",
            "ci-raft-failover.sh must stop the elected leader container via docker stop",
        )
        self.assertRegex(
            content,
            r"docker\s+start",
            "ci-raft-failover.sh must restart the stopped leader container via docker start",
        )
        self.assertRegex(
            content,
            r"(?i)(mkdir|create[_-]?folder|folder)",
            "ci-raft-failover.sh must commit and verify folder operations across failover",
        )
        self.assertRegex(
            content,
            r"dfs-metadata-[123]|dfs-metadata-\$\{?",
            "ci-raft-failover.sh must target the 3 metadata containers (dfs-metadata-1..3)",
        )


class TestS104BuildWorkflow(unittest.TestCase):
    """AC-3: .github/workflows/build.yml includes raft-failover-tests CI job."""

    def test_raft_failover_tests_job(self) -> None:
        self.assertTrue(BUILD_WORKFLOW.is_file(), f"Missing {BUILD_WORKFLOW}")
        workflow_text = BUILD_WORKFLOW.read_text(encoding="utf-8")
        job_block = _extract_workflow_job(workflow_text, "raft-failover-tests")
        self.assertIsNotNone(
            job_block,
            "build.yml must define a raft-failover-tests job under jobs:",
        )
        assert job_block is not None

        self.assertIn(
            "docker compose -f deploy/docker-compose.ha.yml",
            job_block,
            "raft-failover-tests must invoke docker compose -f deploy/docker-compose.ha.yml",
        )
        self.assertRegex(
            job_block,
            r"docker compose -f deploy/docker-compose\.ha\.yml[^\n]*up\s+-d",
            "raft-failover-tests must start the HA compose stack with up -d",
        )

        explicit_meta = all(
            f"dfs-metadata-{i}" in job_block for i in (1, 2, 3)
        )
        loop_meta = bool(
            re.search(r"dfs-metadata-\$\{?[A-Za-z0-9_]+\}?", job_block)
            and re.search(r"1\s+2\s+3", job_block)
        )
        self.assertTrue(
            explicit_meta or loop_meta,
            "raft-failover-tests must wait for all 3 metadata containers (dfs-metadata-1..3)",
        )

        explicit_data = all(
            f"dfs-data-{i}" in job_block for i in (1, 2, 3, 4, 5)
        )
        loop_data = bool(
            re.search(r"dfs-data-\$\{?[A-Za-z0-9_]+\}?", job_block)
            and re.search(r"1\s+2\s+3\s+4\s+5", job_block)
        )
        self.assertTrue(
            explicit_data or loop_data,
            "raft-failover-tests must wait for all 5 data containers (dfs-data-1..5)",
        )

        self.assertIn(
            "deploy/scripts/ci-raft-failover.sh",
            job_block,
            "raft-failover-tests must execute deploy/scripts/ci-raft-failover.sh",
        )
        self.assertIn(
            "if: failure()",
            job_block,
            "raft-failover-tests must collect Compose logs on failure()",
        )
        self.assertRegex(
            job_block,
            r"docker compose -f deploy/docker-compose\.ha\.yml[^\n]*logs",
            "raft-failover-tests must run docker compose logs on failure()",
        )
        self.assertIn(
            "if: always()",
            job_block,
            "raft-failover-tests must tear down Compose stack on always()",
        )
        self.assertRegex(
            job_block,
            r"docker compose -f deploy/docker-compose\.ha\.yml[^\n]*down\s+-v\s+--remove-orphans",
            "raft-failover-tests must run down -v --remove-orphans on always()",
        )


class TestS104DeploymentDocs(unittest.TestCase):
    """AC-4: docs/deployment.md documents docker-compose.ha.yml, RAFT_PORT, and RAFT_PEERS."""

    def test_deployment_doc_mentions_ha_compose_and_raft_env(self) -> None:
        self.assertTrue(DEPLOYMENT_DOC.is_file(), f"Missing {DEPLOYMENT_DOC}")
        content = DEPLOYMENT_DOC.read_text(encoding="utf-8")
        self.assertIn(
            "deploy/docker-compose.ha.yml",
            content,
            "docs/deployment.md must document deploy/docker-compose.ha.yml",
        )
        self.assertIn(
            "RAFT_PORT",
            content,
            "docs/deployment.md must document RAFT_PORT",
        )
        self.assertIn(
            "RAFT_PEERS",
            content,
            "docs/deployment.md must document RAFT_PEERS",
        )


if __name__ == "__main__":
    unittest.main()
