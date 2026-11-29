import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_pki as pki
import bootstrap_pki_exports as exports


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires Linux root for ownership checks")
class BootstrapPkiExportTests(unittest.TestCase):
    def test_pfx_certificates_are_stable_password_protected_and_distinct(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pki.initialize(root / "pki")
            state = root / "pki/state"
            secret = root / "password-key"
            secret.write_bytes(b"A" * 43)
            secret.chmod(0o600)
            passwords = set()
            for role, (_, _, bundle_name) in exports.PFX_ROLES.items():
                output = root / role
                exports.publish(state, output, role, password_key=secret)
                current = output / "current"
                self.assertEqual({bundle_name, "password"}, {p.name for p in current.iterdir()})
                password = (current / "password").read_bytes()
                self.assertEqual(43, len(password))
                passwords.add(password)
                check = subprocess.run(["openssl", "pkcs12", "-in", str(current / bundle_name),
                                        "-passin", f"file:{current / 'password'}", "-info", "-noout"],
                                       capture_output=True)
                self.assertEqual(0, check.returncode)
                before = (current / bundle_name).read_bytes()
                exports.publish(state, output, role, password_key=secret)
                self.assertEqual(before, (current / bundle_name).read_bytes())
            self.assertEqual(len(exports.PFX_ROLES), len(passwords))
            secret.write_bytes(b"B" * 43)
            with self.assertRaises(ValueError):
                exports.publish(state, root / "docs-server", "docs-server", password_key=secret)

    def test_roles_receive_only_their_keys_and_reuse_verified_output(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pki.initialize(root / "pki")
            state = root / "pki/state"
            outputs = root / "outputs"
            for role, files in exports.ROLES.items():
                output = outputs / role
                exports.publish(state, output, role)
                current = output / "current"
                self.assertEqual(set(files), {p.name for p in current.iterdir()})
                self.assertNotIn("ca.key", {p.name for p in current.iterdir()})
                for item in current.iterdir():
                    self.assertEqual(0o440, item.stat().st_mode & 0o777)
                    self.assertEqual(10001, item.stat().st_gid)
                before = os.readlink(current)
                exports.publish(state, output, role)
                self.assertEqual(before, os.readlink(current))
            gateway = outputs / "cloud-gateway/current"
            self.assertNotEqual((gateway / "authority-client.key").read_bytes(),
                                (gateway / "inference-client.key").read_bytes())
            self.assertNotEqual((gateway / "inference-client.key").read_bytes(),
                                (gateway / "liveui-client.key").read_bytes())
            self.assertNotEqual((outputs / "inference/current/health-client.key").read_bytes(),
                                (outputs / "liveui/current/health-client.key").read_bytes())
            wrong_service = subprocess.run(
                ["openssl", "verify", "-purpose", "sslclient", "-CAfile",
                 str(outputs / "inference/current/gateway-client-ca.crt"),
                 str(outputs / "liveui/current/health-client.crt")], capture_output=True)
            self.assertNotEqual(0, wrong_service.returncode)
            root.chmod(0o711)
            for uid, groups, allowed in ((10001, [10001], True), (101, [10001], True), (1000, [1000], False)):
                child = os.fork()
                if child == 0:
                    try:
                        os.setgroups(groups)
                        os.setgid(uid)
                        os.setuid(uid)
                        (outputs / "worker-tls/current/server.key").read_bytes()
                        os._exit(0)
                    except PermissionError:
                        os._exit(1)
                    except Exception:
                        os._exit(2)
                _, status = os.waitpid(child, 0)
                self.assertEqual(0 if allowed else 1, os.waitstatus_to_exitcode(status), uid)

    def test_corruption_and_uncoordinated_rotation_fail_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pki.initialize(root / "first")
            pki.initialize(root / "second")
            output = root / "output"
            exports.publish(root / "first/state", output, "inference")
            active = os.readlink(output / "current")
            with self.assertRaisesRegex(ValueError, "pki_export_rotation_required"):
                exports.publish(root / "second/state", output, "inference")
            self.assertEqual(active, os.readlink(output / "current"))
            target = output / "current/server.crt"
            target.write_bytes(b"corrupted")
            with self.assertRaisesRegex(ValueError, "pki_export_revision_invalid"):
                exports.publish(root / "first/state", output, "inference")
            self.assertEqual(active, os.readlink(output / "current"))

    def test_interrupted_export_does_not_publish_partial_release(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pki.initialize(root / "pki")
            output = root / "output"
            with patch.object(exports.os, "rename", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    exports.publish(root / "pki/state", output, "liveui")
            self.assertFalse((output / "current").exists())
            exports.publish(root / "pki/state", output, "liveui")
            self.assertTrue((output / "current/server.crt").is_file())


if __name__ == "__main__":
    unittest.main()
