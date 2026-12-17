import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_postgres as postgres


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires root ownership checks")
class PostgresBootstrapTests(unittest.TestCase):
    def test_fresh_credential_is_persistent_and_restricted(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output = Path(directory) / "state", Path(directory) / "output"
            postgres.publish(state, output, "openconnect")
            secret = (output / "password").read_bytes()
            self.assertEqual(secret, (state / "state/secrets/postgres-password").read_bytes())
            self.assertEqual(0o440, (output / "password").stat().st_mode & 0o777)
            self.assertEqual(10001, (output / "password").stat().st_gid)
            self.assertEqual(0o600, (state / "postgres-identity.json").stat().st_mode & 0o777)
            os.chmod(directory, 0o711)
            for uid in (70, 10001):
                child = os.fork()
                if child == 0:
                    try:
                        os.setgroups([10001])
                        os.setgid(uid)
                        os.setuid(uid)
                        os._exit(0 if (output / "password").read_bytes() == secret else 1)
                    except Exception:
                        os._exit(1)
                _, status = os.waitpid(child, 0)
                self.assertEqual(0, os.waitstatus_to_exitcode(status))
            inode = (output / "password").stat().st_ino
            postgres.publish(state, output, "openconnect")
            self.assertEqual(inode, (output / "password").stat().st_ino)

    def test_legacy_credential_is_adopted_once_and_conflicts_fail_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output = Path(directory) / "state", Path(directory) / "output"
            postgres.publish(state, output, "existing", "legacy-'\"-credential")
            postgres.publish(state, output, "existing")
            self.assertEqual(b"legacy-'\"-credential", (output / "password").read_bytes())
            for username, password in (("other", ""), ("existing", "new-password")):
                with self.assertRaisesRegex(ValueError, "postgres_identity_conflict"):
                    postgres.publish(state, output, username, password)
            self.assertEqual("existing", json.loads((state / "postgres-identity.json").read_bytes())["username"])

    def test_stale_export_reconciles_and_existing_data_adopts_valid_export(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state, output, data = root / "state", root / "output", root / "data"
            data.mkdir()
            postgres.publish(state, output, "openconnect", data_root=data)
            secret = (output / "password").read_bytes()
            target = output / "password"
            target.write_bytes(b"unexpected")
            postgres.publish(state, output, "openconnect", data_root=data)
            self.assertEqual(secret, target.read_bytes())
            shutil.rmtree(state)
            postgres.publish(state, output, "openconnect", data_root=data)
            regenerated = target.read_bytes()
            self.assertNotEqual(secret, regenerated)
            (data / "PG_VERSION").write_text("16", encoding="ascii")
            shutil.rmtree(state)
            postgres.publish(state, output, "openconnect", data_root=data)
            self.assertEqual(regenerated, target.read_bytes())
            self.assertTrue(json.loads((state / "postgres-identity.json").read_bytes())["existingData"])

    def test_existing_database_requires_legacy_credential_before_selection(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output, data = (Path(directory) / name for name in ("state", "output", "data"))
            data.mkdir()
            (data / "PG_VERSION").write_text("16", encoding="ascii")
            with self.assertRaisesRegex(ValueError, "postgres_existing_credential_required"):
                postgres.publish(state, output, "openconnect", data_root=data)
            self.assertFalse((state / "postgres-identity.json").exists())
            postgres.publish(state, output, "openconnect", "existing-password", data_root=data)
            self.assertEqual(b"existing-password", (output / "password").read_bytes())
            self.assertTrue(json.loads((state / "postgres-identity.json").read_bytes())["existingData"])
            self.assertEqual("16", (data / "PG_VERSION").read_text(encoding="ascii"))


if __name__ == "__main__":
    unittest.main()
