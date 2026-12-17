import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_worker_secrets as bootstrap


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires root ownership checks")
class WorkerSecretsTests(unittest.TestCase):
    def _paths(self, directory):
        root = Path(directory)
        exports = root / "exports"
        exports.mkdir()
        for name in bootstrap.ROLES:
            (exports / name).mkdir()
        return root / "state", exports

    def test_generated_secrets_are_distinct_persistent_and_restricted(self):
        with tempfile.TemporaryDirectory() as directory:
            state, exports = self._paths(directory)
            bootstrap.publish(state, exports)
            values = {name: (exports / name / "value").read_bytes() for name in bootstrap.ROLES}
            self.assertNotEqual(values["worker-token"], values["scan-token"])
            self.assertEqual(64, len(values["signing-key"]))
            self.assertEqual(0o440, (exports / "signing-key/value").stat().st_mode & 0o777)
            bootstrap.publish(state, exports)
            self.assertEqual(values, {name: (exports / name / "value").read_bytes() for name in bootstrap.ROLES})
            (exports / "worker-token/value").write_bytes(b"stale-value")
            bootstrap.publish(state, exports)
            self.assertEqual(values["worker-token"], (exports / "worker-token/value").read_bytes())
            shutil.rmtree(state)
            bootstrap.publish(state, exports)
            healed = {name: (exports / name / "value").read_bytes() for name in bootstrap.ROLES}
            self.assertNotEqual(values, healed)
            self.assertEqual(64, len(healed["signing-key"]))
            self.assertEqual(0o440, (exports / "signing-key/value").stat().st_mode & 0o777)

    def test_legacy_credentials_are_adopted_once_and_never_replaced(self):
        with tempfile.TemporaryDirectory() as directory:
            state, exports = self._paths(directory)
            legacy = {"worker-token": "existing-worker-token", "scan-token": "existing-scanner-token",
                      "signing-key": "AB" * 32}
            bootstrap.publish(state, exports, legacy)
            self.assertEqual(b"ab" * 32, (exports / "signing-key/value").read_bytes())
            bootstrap.publish(state, exports, legacy)
            with self.assertRaisesRegex(ValueError, "worker_secret_conflict"):
                bootstrap.publish(state, exports, dict(legacy, **{"worker-token": "another-worker-token"}))
            self.assertEqual(b"existing-worker-token", (exports / "worker-token/value").read_bytes())

    def test_duplicate_tokens_and_bad_signing_key_fail_before_selection(self):
        with tempfile.TemporaryDirectory() as directory:
            state, exports = self._paths(directory)
            legacy = {"worker-token": "same-token-12345", "scan-token": "same-token-12345", "signing-key": "aa" * 32}
            with self.assertRaisesRegex(ValueError, "worker_secret_conflict"):
                bootstrap.publish(state, exports, legacy)
            self.assertFalse((state / "worker-secrets.json").exists())
            with self.assertRaisesRegex(ValueError, "worker_secret_invalid"):
                bootstrap.publish(state, exports, dict(legacy, **{"scan-token": "different-token", "signing-key": "bad"}))


if __name__ == "__main__":
    unittest.main()
