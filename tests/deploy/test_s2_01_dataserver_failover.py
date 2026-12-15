"""Tests for Issue #58 ([S2-01] Test failover + replication in CI).

Standard-library unittest suite covering:
1. deploy/scripts/ci-dataserver-failover.sh Data Server failover & replication harness.
2. .github/workflows/build.yml dataserver-failover-tests CI job (while preserving existing jobs).
3. docs/deployment.md documentation for ci-dataserver-failover.sh and dataserver-failover-tests.
4. Secret hygiene and Compose file preservation.
"""

from __future__ import annotations

import re
import subprocess
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DEPLOY_DIR = REPO_ROOT / "deploy"
STAGE1_COMPOSE = DEPLOY_DIR / "docker-compose.yml"
HA_COMPOSE = DEPLOY_DIR / "docker-compose.ha.yml"
FAILOVER_SCRIPT = DEPLOY_DIR / "scripts" / "ci-dataserver-failover.sh"
BUILD_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "build.yml"
DEPLOYMENT_DOC = REPO_ROOT / "docs" / "deployment.md"

EXPECTED_PROTOCOL_OPCODES = [
    ("Hello", r"0x01"),
    ("Login", r"0x10"),
    ("ClusterStatus", r"0x6[Ee]"),
    ("CreateUpload", r"0x30"),
    ("WriteChunk", r"0x40"),
    ("CommitUpload", r"0x31"),
    ("Open", r"0x33"),
    ("ReadChunk", r"0x41"),
]

SECRET_PATTERNS = [
    ("GitHub classic token", r"ghp_[A-Za-z0-9]{20,}"),
    ("GitHub fine-grained token", r"github_pat_[A-Za-z0-9_]{20,}"),
    ("AWS access key", r"AKIA[0-9A-Z]{16}"),
    ("Private key block", r"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----"),
]


def _extract_workflow_job(workflow_text: str, job_name: str) -> str | None:
    """Return the raw YAML block for a top-level job under jobs:."""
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


class TestS201DataServerFailoverScript(unittest.TestCase):
    """AC-1: deploy/scripts/ci-dataserver-failover.sh syntax, protocol opcodes, and adaptive failover flow."""

    def _read_script(self) -> str:
        self.assertTrue(
            FAILOVER_SCRIPT.is_file(),
            f"Missing Data Server failover verification script: {FAILOVER_SCRIPT}",
        )
        return FAILOVER_SCRIPT.read_text(encoding="utf-8")

    def test_failover_script_exists_shebang_strict_mode_and_bash_syntax(self) -> None:
        content = self._read_script()
        first_line = content.splitlines()[0] if content.splitlines() else ""
        self.assertEqual(
            first_line.strip(),
            "#!/usr/bin/env bash",
            "ci-dataserver-failover.sh must start with #!/usr/bin/env bash",
        )
        self.assertRegex(
            content,
            r"(?m)^set -euo pipefail\s*$",
            "ci-dataserver-failover.sh must enable strict mode (set -euo pipefail)",
        )
        result = subprocess.run(
            ["bash", "-n", str(FAILOVER_SCRIPT)],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(
            result.returncode,
            0,
            f"bash -n failed on {FAILOVER_SCRIPT}: {result.stderr}",
        )

    def test_failover_script_uses_docs_protocol_message_types(self) -> None:
        content = self._read_script()
        for name, opcode_pattern in EXPECTED_PROTOCOL_OPCODES:
            with self.subTest(message_type=name, opcode=opcode_pattern):
                self.assertRegex(
                    content,
                    opcode_pattern,
                    f"ci-dataserver-failover.sh must reference docs/protocol.md {name} ({opcode_pattern})",
                )

    def test_failover_script_verifies_five_alive_data_servers_and_upload_replication(self) -> None:
        content = self._read_script()
        self.assertIn(
            "dataServers",
            content,
            "ci-dataserver-failover.sh must inspect dataServers from ClusterStatus",
        )
        self.assertIn(
            "Alive",
            content,
            "ci-dataserver-failover.sh must verify Alive Data Server status",
        )
        self.assertRegex(
            content,
            r"(?s)(EXPECTED_DATA_SERVERS|alive[^\n]*5|==\s*5|>=\s*5|len\([^)]*alive[^)]*\)[^\n]*5)",
            "ci-dataserver-failover.sh must verify 5 Alive Data Servers before failover",
        )
        self.assertIn(
            "targets",
            content,
            "ci-dataserver-failover.sh must pass WriteChunk targets when len(servers) >= 2",
        )
        self.assertRegex(
            content,
            r"(?i)sha256",
            "ci-dataserver-failover.sh must verify chunk/file integrity with SHA-256",
        )

    def test_failover_script_handles_stop_dead_adaptive_verification_and_rejoin(self) -> None:
        content = self._read_script()
        self.assertRegex(
            content,
            r"docker\s+stop",
            "ci-dataserver-failover.sh must stop a Data Server holding a chunk (docker stop default)",
        )
        self.assertRegex(
            content,
            r"docker\s+start",
            "ci-dataserver-failover.sh must restart the stopped Data Server (docker start default)",
        )
        self.assertIn(
            "Dead",
            content,
            "ci-dataserver-failover.sh must wait for the stopped Data Server to reach Dead status in ClusterStatus",
        )
        self.assertIn(
            "Unavailable",
            content,
            "ci-dataserver-failover.sh must verify Unavailable on affected 1-replica file when len(servers) == 1",
        )
        self.assertRegex(
            content,
            r"(len\([^)]*servers[^)]*\)\s*(>=\s*2|>\s*1|==\s*1)|replica_count\s*(>=\s*2|>\s*1|==\s*1))",
            "ci-dataserver-failover.sh must adaptively branch based on replica count (len(servers) >= 2 vs == 1)",
        )
        self.assertRegex(
            content,
            r"(?s)(==\s*4|>=\s*4|remaining[^\n]*4|4[^\n]*Alive)",
            "ci-dataserver-failover.sh must verify new upload/download on remaining 4 Alive Data Servers in 1-replica mode",
        )

    def test_failover_script_verifies_replication_endpoint_readiness_before_upload(self) -> None:
        content = self._read_script()
        self.assertIn(
            "verify_client_data_endpoints",
            content,
            "ci-dataserver-failover.sh must verify client Hello connectivity to all Data Server endpoints",
        )
        self.assertIn(
            "verify_peer_replication_endpoints",
            content,
            "ci-dataserver-failover.sh must verify container-to-container replication endpoint reachability",
        )
        self.assertLess(
            content.index("verify_peer_replication_endpoints \"$INITIAL_CLUSTER_JSON\""),
            content.index("dfs_py upload_initial"),
            "Replication endpoint readiness check must run before upload_initial",
        )


class TestS201BuildWorkflow(unittest.TestCase):
    """AC-2: .github/workflows/build.yml adds dataserver-failover-tests while preserving existing jobs."""

    def test_existing_ci_jobs_preserved(self) -> None:
        self.assertTrue(BUILD_WORKFLOW.is_file(), f"Missing {BUILD_WORKFLOW}")
        workflow_text = BUILD_WORKFLOW.read_text(encoding="utf-8")
        for existing_job in ("build-test", "acceptance-tests", "raft-failover-tests"):
            with self.subTest(job=existing_job):
                self.assertIsNotNone(
                    _extract_workflow_job(workflow_text, existing_job),
                    f"build.yml must preserve existing job {existing_job}",
                )

    def test_dataserver_failover_tests_job(self) -> None:
        self.assertTrue(BUILD_WORKFLOW.is_file(), f"Missing {BUILD_WORKFLOW}")
        workflow_text = BUILD_WORKFLOW.read_text(encoding="utf-8")
        job_block = _extract_workflow_job(workflow_text, "dataserver-failover-tests")
        self.assertIsNotNone(
            job_block,
            "build.yml must define a dataserver-failover-tests job under jobs:",
        )
        assert job_block is not None

        self.assertRegex(
            job_block,
            r"docker compose -f deploy/docker-compose\.ha\.yml --env-file deploy/env/local\.example\.env --profile metadata --profile data up -d --build",
            "dataserver-failover-tests must start deploy/docker-compose.ha.yml with --env-file deploy/env/local.example.env --profile metadata --profile data up -d --build",
        )

        explicit_meta = all(f"dfs-metadata-{i}" in job_block for i in (1, 2, 3))
        loop_meta = bool(
            re.search(r"dfs-metadata-\$\{?[A-Za-z0-9_]+\}?", job_block)
            and re.search(r"1\s+2\s+3", job_block)
        )
        self.assertTrue(
            explicit_meta or loop_meta,
            "dataserver-failover-tests must wait for all 3 metadata containers (dfs-metadata-1..3)",
        )

        explicit_data = all(f"dfs-data-{i}" in job_block for i in (1, 2, 3, 4, 5))
        loop_data = bool(
            re.search(r"dfs-data-\$\{?[A-Za-z0-9_]+\}?", job_block)
            and re.search(r"1\s+2\s+3\s+4\s+5", job_block)
        )
        self.assertTrue(
            explicit_data or loop_data,
            "dataserver-failover-tests must wait for all 5 data containers (dfs-data-1..5)",
        )

        self.assertRegex(
            job_block,
            r"BIND_HOST=0\.0\.0\.0",
            "dataserver-failover-tests must bind ports on 0.0.0.0 so Data Server containers can reach peer replication endpoints",
        )
        self.assertIn(
            "DATA_ADVERTISE_HOST=",
            job_block,
            "dataserver-failover-tests must set a host-routable DATA_ADVERTISE_HOST instead of 127.0.0.1",
        )
        self.assertLess(
            job_block.index("DATA_ADVERTISE_HOST="),
            job_block.index("docker compose -f deploy/docker-compose.ha.yml"),
            "DATA_ADVERTISE_HOST must be configured before starting Compose",
        )

        self.assertIn(
            "deploy/scripts/ci-dataserver-failover.sh",
            job_block,
            "dataserver-failover-tests must run deploy/scripts/ci-dataserver-failover.sh",
        )
        self.assertIn(
            "if: failure()",
            job_block,
            "dataserver-failover-tests must collect Compose logs on if: failure()",
        )
        self.assertRegex(
            job_block,
            r"docker compose -f deploy/docker-compose\.ha\.yml[^\n]*logs",
            "dataserver-failover-tests must run docker compose logs on failure()",
        )
        self.assertIn(
            "if: always()",
            job_block,
            "dataserver-failover-tests must tear down Compose stack on if: always()",
        )
        self.assertRegex(
            job_block,
            r"docker compose -f deploy/docker-compose\.ha\.yml[^\n]*down\s+-v\s+--remove-orphans",
            "dataserver-failover-tests must run down -v --remove-orphans on always()",
        )


class TestS201DeploymentDocs(unittest.TestCase):
    """AC-3: docs/deployment.md documents ci-dataserver-failover.sh and dataserver-failover-tests."""

    def test_deployment_doc_mentions_dataserver_failover_script_and_job(self) -> None:
        self.assertTrue(DEPLOYMENT_DOC.is_file(), f"Missing {DEPLOYMENT_DOC}")
        content = DEPLOYMENT_DOC.read_text(encoding="utf-8")
        self.assertIn(
            "deploy/scripts/ci-dataserver-failover.sh",
            content,
            "docs/deployment.md must document deploy/scripts/ci-dataserver-failover.sh",
        )
        self.assertIn(
            "dataserver-failover-tests",
            content,
            "docs/deployment.md must document the dataserver-failover-tests CI job",
        )


class TestS201HygieneAndComposeIntact(unittest.TestCase):
    """AC-4: No secrets committed and Compose files remain intact."""

    def test_no_secrets_in_failover_script(self) -> None:
        self.assertTrue(
            FAILOVER_SCRIPT.is_file(),
            f"Missing Data Server failover verification script: {FAILOVER_SCRIPT}",
        )
        content = FAILOVER_SCRIPT.read_text(encoding="utf-8")
        for label, pattern in SECRET_PATTERNS:
            with self.subTest(secret_type=label):
                self.assertNotRegex(
                    content,
                    pattern,
                    f"Potential {label} found in {FAILOVER_SCRIPT}",
                )

    def test_compose_files_remain_intact(self) -> None:
        self.assertTrue(STAGE1_COMPOSE.is_file(), f"Missing {STAGE1_COMPOSE}")
        self.assertTrue(HA_COMPOSE.is_file(), f"Missing {HA_COMPOSE}")
        stage1_text = STAGE1_COMPOSE.read_text(encoding="utf-8")
        ha_text = HA_COMPOSE.read_text(encoding="utf-8")
        self.assertIn("dfs-metadata", stage1_text)
        for idx in (1, 2, 3):
            self.assertIn(f"dfs-metadata-{idx}", ha_text)
        for idx in (1, 2, 3, 4, 5):
            self.assertIn(f"dfs-data-{idx}", ha_text)


if __name__ == "__main__":
    unittest.main()

