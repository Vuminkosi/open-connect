import base64
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_cloud_secrets as cloud
import bootstrap_postgres as postgres


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires root ownership checks")
class CloudSecretsTests(unittest.TestCase):
    def _paths(self, directory, existing=False):
        root = Path(directory)
        state, exports, data = (root / name for name in ("state", "exports", "data"))
        exports.mkdir()
        data.mkdir()
        for name in ("gateway", "inference", "liveui"):
            (exports / name).mkdir()
        if existing:
            (data / "PG_VERSION").write_text("16", encoding="ascii")
        postgres.publish(state, root / "postgres-output", "openconnect",
                         "existing-password" if existing else "", data_root=data)
        return state, exports, (root / "missing-cloud", root / "missing-inference", root / "missing-liveui")

    def test_fresh_secrets_are_stable_distinct_and_shared_only_as_needed(self):
        with tempfile.TemporaryDirectory() as directory:
            state, exports, legacy = self._paths(directory)
            cloud.publish(state, exports, legacy, "v1")
            inference = (exports / "inference/worker-token").read_bytes()
            liveui = (exports / "liveui/worker-token").read_bytes()
            self.assertNotEqual(inference, liveui)
            self.assertEqual(inference, (exports / "gateway/inference-worker-token").read_bytes())
            self.assertEqual(liveui, (exports / "gateway/liveui-worker-token").read_bytes())
            self.assertEqual(0o440, (exports / "gateway/fingerprint-keys.json").stat().st_mode & 0o777)
            self.assertFalse((exports / "inference/fingerprint-keys.json").exists())
            cloud.publish(state, exports, legacy, "v1")
            self.assertEqual(inference, (exports / "inference/worker-token").read_bytes())
            (exports / "inference/worker-token").write_bytes(b"changed")
            cloud.publish(state, exports, legacy, "v1")
            self.assertEqual(inference, (exports / "inference/worker-token").read_bytes())
            with self.assertRaisesRegex(ValueError, "cloud_secret_rotation_required"):
                cloud.publish(state, exports, legacy, "v2")
            shutil.rmtree(state)
            data = Path(directory) / "data"
            postgres.publish(state, Path(directory) / "postgres-output", "openconnect", data_root=data)
            cloud.publish(state, exports, legacy, "v1")
            healed = (exports / "inference/worker-token").read_bytes()
            self.assertNotEqual(inference, healed)
            self.assertEqual(healed, (exports / "gateway/inference-worker-token").read_bytes())

    def test_existing_install_requires_and_adopts_consistent_legacy_files(self):
        with tempfile.TemporaryDirectory() as directory:
            state, exports, legacy = self._paths(directory, existing=True)
            with self.assertRaisesRegex(ValueError, "cloud_secret_legacy_required"):
                cloud.publish(state, exports, legacy, "old")
            for path in legacy:
                path.mkdir()
            gateway, inference, liveui = legacy
            (gateway / "inference-worker-token").write_text("existing-inference-token", encoding="ascii")
            (inference / "worker-token").write_text("wrong-inference-token", encoding="ascii")
            (gateway / "liveui-worker-token").write_text("existing-liveui-token", encoding="ascii")
            (liveui / "worker-token").write_text("existing-liveui-token", encoding="ascii")
            keyring = "old:" + base64.b64encode(b"k" * 32).decode("ascii")
            (gateway / "fingerprint-keys.json").write_text(keyring + "\n", encoding="ascii")
            with self.assertRaisesRegex(ValueError, "cloud_secret_legacy_mismatch"):
                cloud.publish(state, exports, legacy, "old")
            (inference / "worker-token").write_text("existing-inference-token", encoding="ascii")
            cloud.publish(state, exports, legacy, "old")
            self.assertEqual(keyring, (exports / "gateway/fingerprint-keys.json").read_text(encoding="ascii"))
            self.assertEqual("existing-inference-token", (exports / "inference/worker-token").read_text(encoding="ascii"))

    def test_rejects_corrupted_fingerprint_keyring(self):
        with self.assertRaisesRegex(ValueError, "cloud_secret_keyring_invalid"):
            cloud._keyring("key:" + base64.b64encode(b"short").decode("ascii"), "key")
        with self.assertRaisesRegex(ValueError, "cloud_secret_keyring_invalid"):
            cloud._keyring("key:" + base64.b64encode(b"k" * 32).decode("ascii"), "other")


if __name__ == "__main__":
    unittest.main()
