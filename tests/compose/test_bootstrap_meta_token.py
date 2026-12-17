import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_meta_token as bootstrap


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires Linux root for ownership checks")
class BootstrapMetaTokenTests(unittest.TestCase):
    def test_token_is_stable_restricted_and_matches_state(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output = Path(directory) / "state", Path(directory) / "output"
            bootstrap.publish(state, output)
            token = (output / "proxy-token").read_bytes()
            self.assertEqual(token, (state / "state/secrets/meta-proxy-token").read_bytes())
            self.assertEqual(0o440, (output / "proxy-token").stat().st_mode & 0o777)
            self.assertEqual(10001, (output / "proxy-token").stat().st_gid)
            os.chmod(directory, 0o711)
            for uid in (1000, 10001):
                child = os.fork()
                if child == 0:
                    try:
                        os.setgroups([10001])
                        os.setgid(uid)
                        os.setuid(uid)
                        os._exit(0 if (output / "proxy-token").read_bytes() == token else 1)
                    except Exception:
                        os._exit(1)
                _, status = os.waitpid(child, 0)
                self.assertEqual(0, os.waitstatus_to_exitcode(status), uid)
            bootstrap.publish(state, output)
            self.assertEqual(token, (output / "proxy-token").read_bytes())

    def test_corrupt_or_drifted_token_self_heals_from_state(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output = Path(directory) / "state", Path(directory) / "output"
            bootstrap.publish(state, output)
            expected = (output / "proxy-token").read_bytes()
            token = output / "proxy-token"
            token.write_bytes(b"corrupted")
            token.chmod(0o644)
            bootstrap.publish(state, output)
            self.assertEqual(expected, token.read_bytes())
            self.assertEqual(0o440, token.stat().st_mode & 0o777)

    def test_lost_state_reinitializes_and_reconciles_export(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output = Path(directory) / "state", Path(directory) / "output"
            bootstrap.publish(state, output)
            first = (output / "proxy-token").read_bytes()
            shutil.rmtree(state)
            bootstrap.publish(state, output)
            self.assertTrue((state / "state").is_dir())
            healed = (output / "proxy-token").read_bytes()
            self.assertNotEqual(first, healed)
            self.assertEqual(healed, (state / "state/secrets/meta-proxy-token").read_bytes())

    def test_symlink_token_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            state, output = Path(directory) / "state", Path(directory) / "output"
            bootstrap.publish(state, output)
            token = output / "proxy-token"
            token.unlink()
            token.symlink_to("/etc/hosts")
            with self.assertRaisesRegex(ValueError, "meta_token_mismatch"):
                bootstrap.publish(state, output)


if __name__ == "__main__":
    unittest.main()
