import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_minio_root as bootstrap


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires root ownership checks")
class MinioRootBootstrapTests(unittest.TestCase):
    def test_fresh_root_identity_is_unique_stable_and_restricted(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, output, data = (root / name for name in ("state", "output", "data"))
            data.mkdir()
            bootstrap.publish(state, output, data)
            user = (output / "access-key").read_bytes()
            password = (output / "secret-key").read_bytes()
            self.assertEqual(20, len(user))
            self.assertGreaterEqual(len(password), 32)
            self.assertNotEqual(user, password)
            self.assertEqual(0o440, (output / "secret-key").stat().st_mode & 0o777)
            self.assertEqual(10001, (output / "secret-key").stat().st_gid)
            bootstrap.publish(state, output, data)
            self.assertEqual(user, (output / "access-key").read_bytes())
            self.assertEqual(password, (output / "secret-key").read_bytes())
            with self.assertRaisesRegex(ValueError, "minio_identity_conflict"):
                bootstrap.publish(state, output, data, "other-user", "other-password")
            shutil.rmtree(state)
            with self.assertRaisesRegex(ValueError, "minio_state_missing"):
                bootstrap.publish(state, output, data)

    def test_existing_data_requires_complete_legacy_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, output, data = (root / name for name in ("state", "output", "data"))
            data.mkdir()
            (data / ".minio.sys").mkdir()
            with self.assertRaisesRegex(ValueError, "minio_existing_credentials_required"):
                bootstrap.publish(state, output, data)
            self.assertFalse((state / "minio-root-identity.json").exists())
            bootstrap.publish(state, output, data, "existing-user", "existing-password")
            self.assertEqual(b"existing-user", (output / "access-key").read_bytes())
            self.assertEqual(b"existing-password", (output / "secret-key").read_bytes())
            self.assertTrue((data / ".minio.sys").is_dir())

    def test_invalid_or_changed_credentials_fail_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, output, data = (root / name for name in ("state", "output", "data"))
            data.mkdir()
            with self.assertRaisesRegex(ValueError, "minio_credential_invalid"):
                bootstrap.publish(state, output, data, "invalid=user", "existing-password")
            bootstrap.publish(state, output, data)
            (output / "secret-key").write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "minio_credential_conflict"):
                bootstrap.publish(state, output, data)


if __name__ == "__main__":
    unittest.main()
