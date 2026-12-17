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
    def test_attachment_identity_is_independent_stable_and_recovers_published_file(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, root_output, app_output, attachment, data = (root / name for name in ("state", "root", "app", "attachment", "data"))
            data.mkdir()
            bootstrap.publish(state, root_output, data)
            root_user = (root_output / "access-key").read_text(encoding="ascii")
            bootstrap.publish(state, app_output, data, role="app", forbidden_user=root_user)
            app_user = (app_output / "access-key").read_text(encoding="ascii")
            (data / ".minio.sys").mkdir()
            with self.assertRaisesRegex(ValueError, "minio_app_root_identity_forbidden"):
                bootstrap.publish(state, attachment, data, app_user, "other-secret-value", role="attachment", forbidden_user=root_user, forbidden_users=(app_user,))
            self.assertFalse((state / "minio-attachment-identity.json").exists())
            bootstrap.publish(state, attachment, data, role="attachment", forbidden_user=root_user, forbidden_users=(app_user,))
            user = (attachment / "access-key").read_bytes()
            secret = (attachment / "secret-key").read_bytes()
            self.assertNotIn(user, {(root_output / "access-key").read_bytes(), (app_output / "access-key").read_bytes()})
            self.assertNotIn(secret, {(root_output / "secret-key").read_bytes(), (app_output / "secret-key").read_bytes()})
            self.assertEqual(40, len(secret))
            (attachment / "secret-key").unlink()
            bootstrap.publish(state, attachment, data, role="attachment", forbidden_user=root_user, forbidden_users=(app_user,))
            self.assertEqual(user, (attachment / "access-key").read_bytes())
            self.assertEqual(secret, (attachment / "secret-key").read_bytes())
            with self.assertRaisesRegex(ValueError, "minio_app_root_identity_forbidden"):
                bootstrap.publish(state, attachment, data, role="attachment", forbidden_users=(user.decode("ascii"),))
            (state / "minio-attachment-identity.json").unlink()
            (attachment / "access-key").unlink()
            (attachment / "secret-key").unlink()
            with self.assertRaisesRegex(ValueError, "minio_state_missing"):
                bootstrap.publish(state, attachment, data, role="attachment", forbidden_user=root_user, forbidden_users=(app_user,))

    def test_application_identity_is_separate_and_stable_with_existing_data(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, root_output, app_output, data = (root / name for name in ("state", "root", "app", "data"))
            data.mkdir()
            bootstrap.publish(state, root_output, data)
            (data / ".minio.sys").mkdir()
            root_user = (root_output / "access-key").read_text(encoding="ascii")
            with self.assertRaisesRegex(ValueError, "minio_app_root_identity_forbidden"):
                bootstrap.publish(state, app_output, data, root_user, "legacy-password", role="app", forbidden_user=root_user)
            self.assertFalse((state / "minio-app-identity.json").exists())
            bootstrap.publish(state, app_output, data, role="app")
            self.assertNotEqual((root_output / "access-key").read_bytes(), (app_output / "access-key").read_bytes())
            self.assertNotEqual((root_output / "secret-key").read_bytes(), (app_output / "secret-key").read_bytes())
            app_secret = (app_output / "secret-key").read_bytes()
            self.assertEqual(40, len(app_secret))
            bootstrap.publish(state, app_output, data, role="app")
            self.assertEqual(app_secret, (app_output / "secret-key").read_bytes())

    def test_application_rejects_oversized_import_without_writing_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, output, data = (root / name for name in ("state", "output", "data"))
            data.mkdir()
            with self.assertRaisesRegex(ValueError, "minio_app_secret_length_invalid"):
                bootstrap.publish(state, output, data, "app-user", "x" * 64, role="app")
            self.assertFalse((state / "minio-app-identity.json").exists())
            self.assertFalse((output / "secret-key").exists())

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
            bootstrap.publish(state, output, data)
            healed_user = (output / "access-key").read_bytes()
            healed_password = (output / "secret-key").read_bytes()
            self.assertNotEqual(user, healed_user)
            self.assertNotEqual(password, healed_password)
            (data / ".minio.sys").mkdir()
            shutil.rmtree(state)
            bootstrap.publish(state, output, data)
            self.assertEqual(healed_user, (output / "access-key").read_bytes())
            self.assertEqual(healed_password, (output / "secret-key").read_bytes())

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
            expected_secret = (output / "secret-key").read_bytes()
            (output / "secret-key").write_bytes(b"changed")
            bootstrap.publish(state, output, data)
            self.assertEqual(expected_secret, (output / "secret-key").read_bytes())


if __name__ == "__main__":
    unittest.main()
