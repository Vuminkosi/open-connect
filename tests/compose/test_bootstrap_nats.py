import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_nats as nats


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires root ownership checks")
class NatsBootstrapTests(unittest.TestCase):
    def test_generated_credentials_are_distinct_persistent_and_separated(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, app, admin, data = (root / name for name in ("state", "app", "admin", "data"))
            data.mkdir()
            args = (state, app, admin, data, "app", "admin")
            nats.publish(*args)
            app_secret, admin_secret = (app / "password").read_bytes(), (admin / "password").read_bytes()
            self.assertNotEqual(app_secret, admin_secret)
            self.assertEqual(0o440, (app / "password").stat().st_mode & 0o777)
            self.assertEqual(10001, (admin / "password").stat().st_gid)
            nats.publish(*args)
            self.assertEqual(app_secret, (app / "password").read_bytes())
            with self.assertRaisesRegex(ValueError, "nats_identity_conflict"):
                nats.publish(*args, app_password="changed")
            shutil.rmtree(state)
            nats.publish(*args)
            healed_app, healed_admin = (app / "password").read_bytes(), (admin / "password").read_bytes()
            self.assertNotEqual(app_secret, healed_app)
            self.assertNotEqual(admin_secret, healed_admin)
            (data / "jetstream").mkdir()
            shutil.rmtree(state)
            nats.publish(*args)
            self.assertEqual(healed_app, (app / "password").read_bytes())
            self.assertEqual(healed_admin, (admin / "password").read_bytes())

    def test_existing_data_requires_both_legacy_credentials(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, app, admin, data = (root / name for name in ("state", "app", "admin", "data"))
            data.mkdir()
            (data / "jetstream").mkdir()
            args = (state, app, admin, data, "app", "admin")
            with self.assertRaisesRegex(ValueError, "nats_existing_credentials_required"):
                nats.publish(*args, app_password="existing-app")
            self.assertFalse((state / "nats-identity.json").exists())
            nats.publish(*args, app_password="existing@app:1", boot_password="existing-admin")
            self.assertEqual(b"existing@app:1", (app / "password").read_bytes())
            self.assertEqual(b"existing-admin", (admin / "password").read_bytes())

    def test_rejects_unsafe_or_reused_credentials(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            data = root / "data"
            data.mkdir()
            args = (root / "state", root / "app", root / "admin", data, "app", "admin")
            for password in ("unsafe\"value", "same"):
                with self.assertRaisesRegex(ValueError, "nats_credential_invalid"):
                    nats.publish(*args, app_password=password, boot_password="same")


if __name__ == "__main__":
    unittest.main()
