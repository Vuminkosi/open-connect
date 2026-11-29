import importlib.util
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location(
    "fallback_importer", ROOT / "workers/inference/src/openconnect_inference/provision_cloud_model.py")
importer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(importer)


class FallbackImportConfigurationTests(unittest.TestCase):
    def test_missing_digest_cannot_publish_a_model(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "source.gguf"
            target = root / "cache" / "inference.gguf"
            source.write_bytes(b"untrusted-test-content")
            with self.assertRaisesRegex(ValueError, "invalid model import configuration"):
                importer.provision(source, target, "", license_accepted=True, artifact_reviewed=True)
            self.assertFalse(target.exists())


if __name__ == "__main__":
    unittest.main()
