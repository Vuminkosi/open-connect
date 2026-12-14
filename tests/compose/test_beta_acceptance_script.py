"""Verification tests for scripts/beta/acceptance.sh (Task R1)."""

from __future__ import annotations

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
ACCEPTANCE_SCRIPT = ROOT / "scripts" / "beta" / "acceptance.sh"


def to_shell_path(sh_path: str, path: Path) -> str:
    resolved = path.resolve()
    if os.name == "nt" and "system32" in sh_path.lower():
        drive = resolved.drive.rstrip(":").lower()
        rest = resolved.as_posix().split(":", 1)[1]
        return f"/mnt/{drive}{rest}"
    return resolved.as_posix()


class BetaAcceptanceScriptTests(unittest.TestCase):
    def _shell(self) -> str:
        sh = shutil.which("sh") or shutil.which("bash")
        if not sh:
            self.skipTest("POSIX sh/bash not found on PATH")
        return sh

    def test_script_exists_and_uses_lf_line_endings(self) -> None:
        self.assertTrue(ACCEPTANCE_SCRIPT.is_file(), "scripts/beta/acceptance.sh must exist")
        raw = ACCEPTANCE_SCRIPT.read_bytes()
        self.assertNotIn(b"\r\n", raw, "scripts/beta/acceptance.sh must use LF line endings")

    def test_script_passes_shell_syntax_check(self) -> None:
        sh = self._shell()
        res = subprocess.run([sh, "-n", "scripts/beta/acceptance.sh"], cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(0, res.returncode, f"Syntax check failed:\n{res.stdout}\n{res.stderr}")

    def test_cli_validation_rejects_invalid_suite_and_missing_output(self) -> None:
        sh = self._shell()

        help_res = subprocess.run([sh, "scripts/beta/acceptance.sh", "--help"], cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(0, help_res.returncode)
        self.assertIn("--suite", help_res.stdout)

        bad_suite = subprocess.run(
            [sh, "scripts/beta/acceptance.sh", "--suite", "invalid", "--output", "/tmp/unused"],
            cwd=ROOT,
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(0, bad_suite.returncode)

        missing_output = subprocess.run(
            [sh, "scripts/beta/acceptance.sh", "--suite", "core"],
            cwd=ROOT,
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(0, missing_output.returncode)

    def test_missing_env_fails_closed_and_writes_summary_json(self) -> None:
        sh = self._shell()
        with tempfile.TemporaryDirectory(prefix="oc-r1-missing-") as tmp:
            out_dir = Path(tmp) / "out"
            missing_env = Path(tmp) / "does-not-exist.env"
            res = subprocess.run(
                [
                    sh,
                    "scripts/beta/acceptance.sh",
                    "--suite",
                    "core",
                    "--output",
                    to_shell_path(sh, out_dir),
                    "--env-file",
                    to_shell_path(sh, missing_env),
                ],
                cwd=ROOT,
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(0, res.returncode, "Missing env file must fail closed")
            summary_path = out_dir / "summary.json"
            self.assertTrue(summary_path.is_file(), "summary.json must be written on failure")
            summary = json.loads(summary_path.read_text(encoding="utf-8"))
            self.assertEqual("core", summary["suite"])
            self.assertEqual("failed", summary["status"])
            self.assertGreaterEqual(summary["failedGates"], 1)
            self.assertTrue(any(g["name"] == "preflight" and g["status"] == "failed" for g in summary["gates"]))

    def test_invalid_env_fails_closed_without_leaking_secrets(self) -> None:
        sh = self._shell()
        secret_sentinel = "UltraSecretValueDoNotLeak987654321"
        with tempfile.TemporaryDirectory(prefix="oc-r1-badenv-") as tmp:
            out_dir = Path(tmp) / "out"
            env_file = Path(tmp) / ".env.bad"
            env_file.write_text(
                f"POSTGRES_PASSWORD={secret_sentinel}\nOC_TEST_MODE=true\n",
                encoding="utf-8",
            )
            res = subprocess.run(
                [
                    sh,
                    "scripts/beta/acceptance.sh",
                    "--suite",
                    "security",
                    "--output",
                    to_shell_path(sh, out_dir),
                    "--env-file",
                    to_shell_path(sh, env_file),
                ],
                cwd=ROOT,
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(0, res.returncode, "Invalid env must fail closed")
            combined = res.stdout + res.stderr
            self.assertNotIn(secret_sentinel, combined, "stdout/stderr must never leak secret values")
            preflight_log = (out_dir / "preflight.log").read_text(encoding="utf-8")
            self.assertIn(
                "OC_BETA_PUBLIC_HOST must be set and non-empty",
                preflight_log,
                "preflight must name the missing required value",
            )
            self.assertIn("CLOUD_OIDC_CLIENT_SECRET (secret) must be set", preflight_log)
            self.assertNotIn(secret_sentinel, preflight_log, "preflight log must never leak secret values")
            summary_text = (out_dir / "summary.json").read_text(encoding="utf-8")
            self.assertNotIn(secret_sentinel, summary_text, "summary.json must never leak secret values")
            summary = json.loads(summary_text)
            self.assertEqual("security", summary["suite"])
            self.assertEqual("failed", summary["status"])


if __name__ == "__main__":
    unittest.main()
