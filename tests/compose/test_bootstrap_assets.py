import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts" / "beta"))
spec = importlib.util.spec_from_file_location("bootstrap_assets", ROOT / "scripts" / "beta" / "bootstrap_assets.py")
assets = importlib.util.module_from_spec(spec)
spec.loader.exec_module(assets)


class PackagedShellScriptTests(unittest.TestCase):
    def test_freshclam_entrypoint_has_a_valid_shebang(self):
        script = ROOT / "scripts/beta/freshclam-entrypoint.sh"
        self.assertTrue(script.read_bytes().startswith(b"#!/bin/sh\n"))


@unittest.skipUnless(os.name == "posix", "Linux filesystem semantics are required")
class BootstrapAssetsTests(unittest.TestCase):
    def make_source(self, root):
        for name in assets.ASSETS:
            path = root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(name.encode())
            if name == "bin/busybox":
                path.chmod(0o755)

    def test_reuses_valid_release_and_publishes_changed_release(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            self.make_source(source)
            assets.publish(source, target)
            first = os.readlink(target / "current")
            assets.publish(source, target)
            self.assertEqual(first, os.readlink(target / "current"))
            (source / assets.ASSETS[0]).write_bytes(b"updated")
            assets.publish(source, target)
            self.assertNotEqual(first, os.readlink(target / "current"))
            self.assertTrue((target / first).is_dir())
            self.assertEqual(b"updated", (target / "current" / assets.ASSETS[0]).read_bytes())

    def test_publishes_health_probe_as_executable_and_rejects_mode_tampering(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            self.make_source(source)
            assets.publish(source, target)
            probe = target / "current" / "bin" / "busybox"
            self.assertEqual(0o755, probe.stat().st_mode & 0o777)
            probe.chmod(0o644)
            with self.assertRaisesRegex(ValueError, "bootstrap_asset_unavailable"):
                assets.publish(source, target)

    def test_rejects_corrupted_existing_revision(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            self.make_source(source)
            assets.publish(source, target)
            current = os.readlink(target / "current")
            (target / "current" / assets.ASSETS[0]).write_bytes(b"corrupt")
            with self.assertRaisesRegex(ValueError, "bootstrap_assets_revision_invalid"):
                assets.publish(source, target)
            self.assertEqual(current, os.readlink(target / "current"))

    def test_interrupted_publish_preserves_active_revision(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            self.make_source(source)
            assets.publish(source, target)
            first = os.readlink(target / "current")
            (source / assets.ASSETS[0]).write_bytes(b"updated")
            with patch.object(assets.os, "rename", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    assets.publish(source, target)
            self.assertEqual(first, os.readlink(target / "current"))
            assets.publish(source, target)
            self.assertNotEqual(first, os.readlink(target / "current"))

    def test_entrypoint_publishes_without_printing_asset_contents(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            self.make_source(source)
            sentinel = b"private-fixture-do-not-print"
            (source / assets.ASSETS[0]).write_bytes(sentinel)
            env = dict(os.environ, OPENCONNECT_BOOTSTRAP_ASSETS_SOURCE=str(source),
                       OPENCONNECT_BOOTSTRAP_ASSETS_DIR=str(target))
            result = subprocess.run([sys.executable, str(ROOT / "scripts" / "beta" / "bootstrap_assets.py")],
                                    env=env, capture_output=True, timeout=30)
            self.assertEqual(0, result.returncode)
            self.assertEqual(b"bootstrap_assets_ready", result.stdout.strip())
            self.assertNotIn(sentinel, result.stdout + result.stderr)

    def test_entrypoint_reports_missing_asset_without_exposing_paths(self):
        with tempfile.TemporaryDirectory(prefix="private-fixture-") as directory:
            root = Path(directory)
            source = root / "source"
            self.make_source(source)
            (source / assets.ASSETS[0]).unlink()
            env = dict(os.environ, OPENCONNECT_BOOTSTRAP_ASSETS_SOURCE=str(source),
                       OPENCONNECT_BOOTSTRAP_ASSETS_DIR=str(root / "target"))
            result = subprocess.run([sys.executable, str(ROOT / "scripts" / "beta" / "bootstrap_assets.py")],
                                    env=env, capture_output=True, timeout=30)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual(b"bootstrap_asset_unavailable", result.stderr.strip())
            self.assertNotIn(os.fsencode(directory), result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
