import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_app_identity as app
import bootstrap_postgres as postgres


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires root ownership checks")
class AppIdentityTests(unittest.TestCase):
    def _paths(self, directory, existing=False):
        root = Path(directory)
        state, output, data, legacy = (root / name for name in ("state", "output", "data", "legacy"))
        data.mkdir()
        if existing:
            (data / "PG_VERSION").write_text("16", encoding="ascii")
        postgres.publish(state, root / "postgres", "openconnect", "existing-password" if existing else "", data_root=data)
        return state, output, legacy, root / "replay-output"

    def test_fresh_identity_is_persistent_and_restricted(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output, legacy, replay_output = self._paths(directory)
            app.publish(state, output, legacy, replay_output)
            key = (output / "identity-signing-key").read_bytes()
            replay = (replay_output / "value").read_bytes()
            self.assertEqual(key, (state / "state/secrets/identity-signing-key").read_bytes())
            self.assertEqual(0o440, (output / "identity-signing-key").stat().st_mode & 0o777)
            self.assertNotEqual(key, replay)
            self.assertEqual(43, len(replay))
            self.assertEqual(0o440, (replay_output / "value").stat().st_mode & 0o777)
            self.assertFalse((output / "replay-cursor-key").exists())
            app.publish(state, output, legacy, replay_output)
            self.assertEqual(key, (output / "identity-signing-key").read_bytes())
            self.assertEqual(replay, (replay_output / "value").read_bytes())
            shutil.rmtree(state)
            postgres.publish(state, Path(directory) / "postgres", "openconnect", data_root=Path(directory) / "data")
            app.publish(state, output, legacy, replay_output)
            self.assertNotEqual(key, (output / "identity-signing-key").read_bytes())
            self.assertNotEqual(replay, (replay_output / "value").read_bytes())

    def test_replay_key_recovers_export_but_never_regenerates_lost_state(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output, legacy, replay_output = self._paths(directory)
            app.publish(state, output, legacy, replay_output)
            key = (replay_output / "value").read_bytes()
            (state / ".app-replay-cursor-initialized").unlink()
            app.publish(state, output, legacy, replay_output)
            self.assertEqual(key, (replay_output / "value").read_bytes())
            (replay_output / "value").unlink()
            app.publish(state, output, legacy, replay_output)
            self.assertEqual(key, (replay_output / "value").read_bytes())
            (state / "app-replay-cursor-key").unlink()
            (replay_output / "value").unlink()
            with self.assertRaisesRegex(ValueError, "app_identity_replay_state_missing"):
                app.publish(state, output, legacy, replay_output)

    def test_existing_database_requires_legacy_key_and_adopts_it(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output, legacy, replay_output = self._paths(directory, existing=True)
            with self.assertRaisesRegex(ValueError, "app_identity_legacy_required"):
                app.publish(state, output, legacy, replay_output)
            self.assertFalse((state / "app-identity-signing-key").exists())
            legacy.mkdir()
            value = b"existing-identity-key-0123456789abcdef"
            (legacy / "identity-signing-key").write_bytes(value + b"\n")
            app.publish(state, output, legacy, replay_output)
            self.assertEqual(value, (output / "identity-signing-key").read_bytes())
            (output / "identity-signing-key").write_bytes(b"altered")
            app.publish(state, output, legacy, replay_output)
            self.assertEqual(value, (output / "identity-signing-key").read_bytes())


if __name__ == "__main__":
    unittest.main()
