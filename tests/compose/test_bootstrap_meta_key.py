import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_meta_key as bootstrap


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires Linux root for ownership checks")
class BootstrapMetaKeyTests(unittest.TestCase):
    def test_secure_copy_reuse_and_rotation(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, output = root / "source", root / "output"
            source.write_bytes(b"first-example-key\n")
            source.chmod(0o600)
            bootstrap.publish(source, output)
            target = output / "api-key"
            self.assertEqual(b"first-example-key", target.read_bytes())
            self.assertEqual(0o440, target.stat().st_mode & 0o777)
            self.assertEqual(10001, target.stat().st_gid)
            root.chmod(0o711)
            for uid, groups, expected in ((10001, [10001], 0), (1000, [1000], 1)):
                child = os.fork()
                if child == 0:
                    try:
                        os.setgroups(groups)
                        os.setgid(uid)
                        os.setuid(uid)
                        target.read_bytes()
                        os._exit(0)
                    except PermissionError:
                        os._exit(1)
                    except Exception:
                        os._exit(2)
                _, status = os.waitpid(child, 0)
                self.assertEqual(expected, os.waitstatus_to_exitcode(status), uid)
            inode = target.stat().st_ino
            bootstrap.publish(source, output)
            self.assertEqual(inode, target.stat().st_ino)
            source.write_bytes(b"second-example-key")
            bootstrap.publish(source, output)
            self.assertEqual(b"second-example-key", target.read_bytes())
            self.assertNotEqual(inode, target.stat().st_ino)

    def test_invalid_source_and_interrupted_rotation_preserve_key(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, output = root / "source", root / "output"
            source.write_bytes(b"first-example-key")
            bootstrap.publish(source, output)
            source.write_bytes(b"bad\nkey")
            with self.assertRaisesRegex(ValueError, "meta_key_invalid"):
                bootstrap.publish(source, output)
            self.assertEqual(b"first-example-key", (output / "api-key").read_bytes())
            source.write_bytes(b"second-example-key")
            with patch.object(bootstrap.os, "replace", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    bootstrap.publish(source, output)
            self.assertEqual(b"first-example-key", (output / "api-key").read_bytes())
            self.assertEqual({"api-key", ".publish.lock"}, {p.name for p in output.iterdir()})

    def test_rejects_insecure_or_symlink_target(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, output = root / "source", root / "output"
            source.write_bytes(b"example-key")
            bootstrap.publish(source, output)
            target = output / "api-key"
            target.chmod(0o644)
            with self.assertRaisesRegex(ValueError, "meta_key_permissions_invalid"):
                bootstrap.publish(source, output)
            target.unlink()
            target.symlink_to(source)
            with self.assertRaisesRegex(ValueError, "meta_key_output_invalid"):
                bootstrap.publish(source, output)


if __name__ == "__main__":
    unittest.main()
