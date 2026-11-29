import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


MODULE = Path(__file__).resolve().parents[2] / "scripts" / "beta" / "bootstrap_state.py"
spec = importlib.util.spec_from_file_location("bootstrap_state", MODULE)
bootstrap = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bootstrap)


class BootstrapStateTests(unittest.TestCase):
    def test_initialization_is_stable_and_secrets_are_distinct(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            bootstrap.initialize(root)
            identity_path = root / "state" / "identity.json"
            before = identity_path.read_bytes()
            secrets = [(root / "state" / "secrets" / name).read_bytes() for name in bootstrap.SECRET_NAMES]
            self.assertEqual(len(secrets), len(set(secrets)))
            bootstrap.initialize(root)
            self.assertEqual(before, identity_path.read_bytes())
            self.assertEqual(secrets, [(root / "state" / "secrets" / name).read_bytes() for name in bootstrap.SECRET_NAMES])

    def test_missing_secret_fails_closed_without_regenerating_state(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            bootstrap.initialize(root)
            identity = (root / "state" / "identity.json").read_bytes()
            (root / "state" / "secrets" / bootstrap.SECRET_NAMES[0]).unlink()
            with self.assertRaisesRegex(ValueError, "bootstrap_secret_missing"):
                bootstrap.initialize(root)
            self.assertEqual(identity, (root / "state" / "identity.json").read_bytes())

    def test_deleted_state_is_not_silently_regenerated(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            bootstrap.initialize(root)
            shutil.rmtree(root / "state")
            with self.assertRaisesRegex(ValueError, "bootstrap_state_missing"):
                bootstrap.initialize(root)
            self.assertFalse((root / "state").exists())

    def test_interrupted_publish_does_not_expose_partial_state_and_can_retry(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            with patch.object(bootstrap.os, "rename", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    bootstrap.initialize(root)
            self.assertFalse((root / "state").exists())
            bootstrap.initialize(root)
            self.assertEqual(set(json.loads((root / "state" / "identity.json").read_text())), set(bootstrap.IDENTITY_NAMES))

    def test_concurrent_starts_produce_one_stable_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            env = dict(os.environ, OPENCONNECT_BOOTSTRAP_STATE_DIR=str(root))
            processes = [subprocess.Popen([sys.executable, str(MODULE)], env=env,
                                          stdout=subprocess.PIPE, stderr=subprocess.PIPE)
                         for _ in range(4)]
            for process in processes:
                stdout, stderr = process.communicate(timeout=30)
                self.assertEqual(0, process.returncode, stderr.decode())
                self.assertEqual(b"bootstrap_state_ready", stdout.strip())
            bootstrap.initialize(root)
            self.assertEqual(len(list((root / "state" / "secrets").iterdir())), len(bootstrap.SECRET_NAMES))

    @unittest.skipUnless(os.name == "posix", "POSIX permissions are required")
    def test_secret_permissions_are_private_and_insecure_changes_fail_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            bootstrap.initialize(root)
            secret = root / "state" / "secrets" / bootstrap.SECRET_NAMES[0]
            self.assertEqual(0, secret.stat().st_mode & 0o077)
            secret.chmod(0o644)
            with self.assertRaisesRegex(ValueError, "bootstrap_secret_permissions_invalid"):
                bootstrap.initialize(root)

    def test_entrypoint_does_not_print_secrets_or_diagnostics(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "private"
            bootstrap.initialize(root)
            sentinel = (root / "state" / "secrets" / bootstrap.SECRET_NAMES[0]).read_bytes()
            (root / "state" / "secrets" / bootstrap.SECRET_NAMES[1]).unlink()
            env = dict(os.environ, OPENCONNECT_BOOTSTRAP_STATE_DIR=str(root))
            result = subprocess.run([sys.executable, str(MODULE)], env=env, capture_output=True, timeout=30)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual(b"bootstrap_state_unavailable", result.stderr.strip())
            self.assertNotIn(sentinel, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
