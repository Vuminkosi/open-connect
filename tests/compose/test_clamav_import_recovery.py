import hashlib
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("provision_clamav_recovery", ROOT / "scripts/beta/provision_clamav.py")
provisioner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(provisioner)


class ClamAvImportRecoveryTests(unittest.TestCase):
    def test_interrupted_copy_is_ignored_and_valid_assets_are_reused(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            source.mkdir()
            target.mkdir()
            files = {}
            for name in ("main.cvd", "daily.cvd"):
                content = name.encode()
                (source / name).write_bytes(content)
                files[name] = "sha256:" + hashlib.sha256(content).hexdigest()
            manifest = root / "manifest.json"
            manifest.write_text(json.dumps({"files": files}), encoding="utf-8")
            partial = target / ".openconnect-clamav-abcdefgh.partial"
            partial.write_bytes(b"interrupted")
            provisioner.provision(source, manifest, target)
            with patch.object(provisioner.shutil, "copyfileobj", side_effect=AssertionError("unexpected copy")):
                provisioner.provision(source, manifest, target)
            self.assertEqual(b"interrupted", partial.read_bytes())
            self.assertEqual(b"main.cvd", (target / "main.cvd").read_bytes())
            self.assertEqual(b"daily.cvd", (target / "daily.cvd").read_bytes())

    @unittest.skipUnless(hasattr(__import__("os"), "symlink"), "symlinks unavailable")
    def test_recovery_does_not_follow_partial_symlinks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            source.mkdir()
            target.mkdir()
            files = {}
            for name in ("main.cvd", "daily.cvd"):
                content = name.encode()
                (source / name).write_bytes(content)
                files[name] = "sha256:" + hashlib.sha256(content).hexdigest()
            manifest = root / "manifest.json"
            manifest.write_text(json.dumps({"files": files}), encoding="utf-8")
            (target / ".openconnect-clamav-abcdefgh.partial").symlink_to(source / "main.cvd")
            with self.assertRaisesRegex(ValueError, "existing signature database differs"):
                provisioner.provision(source, manifest, target)

    def test_unrecognized_cache_files_are_not_ignored(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, target = root / "source", root / "target"
            source.mkdir()
            target.mkdir()
            files = {}
            for name in ("main.cvd", "daily.cvd"):
                content = name.encode()
                (source / name).write_bytes(content)
                files[name] = "sha256:" + hashlib.sha256(content).hexdigest()
            manifest = root / "manifest.json"
            manifest.write_text(json.dumps({"files": files}), encoding="utf-8")
            (target / "unexpected.ndb").write_bytes(b"unknown")
            with self.assertRaisesRegex(ValueError, "existing signature database differs"):
                provisioner.provision(source, manifest, target)
            self.assertEqual(["unexpected.ndb"], [path.name for path in target.iterdir()])


if __name__ == "__main__":
    unittest.main()
