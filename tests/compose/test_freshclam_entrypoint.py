import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts/beta/freshclam-entrypoint.sh"


@unittest.skipUnless(os.name == "posix", "POSIX shell and file modes are required")
class FreshclamEntrypointTests(unittest.TestCase):
    def test_creates_private_proxy_config_and_passes_verification_options(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            token = "synthetic-token-" + "a" * 32
            token_file = root / "token"
            token_file.write_text(token, encoding="ascii")
            command = root / "freshclam"
            command.write_text("#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$CAPTURE_ARGS\"\n", encoding="ascii")
            command.chmod(0o755)
            script = SCRIPT.read_text(encoding="utf-8").replace(
                "/run/openconnect-meta-token/proxy-token", str(token_file)).replace(
                "/tmp/freshclam.XXXXXXXX", str(root / "freshclam.XXXXXXXX")).replace(
                "/usr/bin/freshclam", str(command))
            args_file = root / "args"
            result = subprocess.run(["sh", "-c", script, "entrypoint", "initialize"],
                                    env={**os.environ, "CAPTURE_ARGS": str(args_file)},
                                    capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertNotIn(token, result.stdout + result.stderr)
            args = args_file.read_text().splitlines()
            self.assertIn("--no-dns", args)
            config = Path(next(a.split("=", 1)[1] for a in args if a.startswith("--config-file=")))
            self.assertEqual(0o600, config.stat().st_mode & 0o777)
            content = config.read_text()
            self.assertIn("DatabaseMirror database.clamav.net\n", content)
            self.assertIn("HTTPProxyServer clamav-egress\n", content)
            self.assertIn("TestDatabases yes\n", content)
            self.assertIn("HTTPProxyPassword " + token + "\n", content)

    def test_invalid_token_is_rejected_without_leaking_it(self):
        with tempfile.TemporaryDirectory() as directory:
            token_file = Path(directory) / "token"
            token_file.write_text("bad token sentinel", encoding="ascii")
            script = SCRIPT.read_text(encoding="utf-8").replace(
                "/run/openconnect-meta-token/proxy-token", str(token_file))
            result = subprocess.run(["sh", "-c", script, "entrypoint", "initialize"],
                                    capture_output=True, text=True, timeout=10)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("clamav_proxy_token_invalid", result.stderr)
            self.assertNotIn("bad token sentinel", result.stdout + result.stderr)

    def test_transient_update_failure_uses_cached_database_but_fails_closed_when_empty(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            token_file = root / "token"
            token_file.write_text("synthetic-token-" + "b" * 32, encoding="ascii")
            db_dir = root / "clamav-db"
            db_dir.mkdir()
            command = root / "freshclam"
            command.write_text("#!/bin/sh\nexit 11\n", encoding="ascii")
            command.chmod(0o755)
            script = SCRIPT.read_text(encoding="utf-8").replace(
                "/run/openconnect-meta-token/proxy-token", str(token_file)).replace(
                "/tmp/freshclam.XXXXXXXX", str(root / "freshclam.XXXXXXXX")).replace(
                "/usr/bin/freshclam", str(command)).replace(
                "db_dir=/var/lib/clamav", f"db_dir={db_dir}")
            empty = subprocess.run(["sh", "-c", script, "entrypoint", "initialize"],
                                   capture_output=True, text=True, timeout=10)
            self.assertEqual(11, empty.returncode)
            (db_dir / "main.cvd").write_bytes(b"main-db")
            (db_dir / "daily.cvd").write_bytes(b"daily-db")
            cached = subprocess.run(["sh", "-c", script, "entrypoint", "initialize"],
                                    capture_output=True, text=True, timeout=10)
            self.assertEqual(0, cached.returncode, cached.stderr)
            self.assertIn("clamav_update_deferred_using_cached_database", cached.stderr)


if __name__ == "__main__":
    unittest.main()
