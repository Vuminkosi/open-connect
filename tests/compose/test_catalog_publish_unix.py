import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_catalog_manifest as catalog


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires a disposable root-owned Unix directory")
class CatalogPublishTests(unittest.TestCase):
    def test_reuse_and_interrupted_replacement(self):
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / "catalog"
            catalog.publish(output, b"old", group=0)
            target = output / "catalog.json"
            original = target.stat()
            self.assertEqual(0o440, original.st_mode & 0o777)
            catalog.publish(output, b"old", group=0)
            self.assertEqual(original.st_ino, target.stat().st_ino)
            with patch.object(catalog.os, "replace", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    catalog.publish(output, b"new", group=0)
            self.assertEqual(b"old", target.read_bytes())
            self.assertFalse(list(output.glob(".catalog-staging-*")))
            catalog.publish(output, b"new", group=0)
            self.assertEqual(b"new", target.read_bytes())

    def test_refuses_symlink_target(self):
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / "catalog"
            catalog.publish(output, b"old", group=0)
            target = output / "catalog.json"
            target.unlink()
            target.symlink_to(Path(temp) / "outside")
            with self.assertRaisesRegex(ValueError, "catalog_output_invalid"):
                catalog.publish(output, b"new", group=0)


if __name__ == "__main__":
    unittest.main()
