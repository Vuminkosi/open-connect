import hashlib
import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("meta_defaults", ROOT / "scripts/beta/meta_defaults.py")
defaults = importlib.util.module_from_spec(spec)
spec.loader.exec_module(defaults)


class MetaDefaultsTests(unittest.TestCase):
    def setUp(self):
        self.contract = ROOT / "infra/beta/meta-provider-contract.json"
        self.environment = {"CLOUD_INFERENCE_PROVIDER": "meta-model-api", "CLOUD_INFERENCE_MODEL_ID": defaults.MODEL,
                            "OPENCONNECT_META_RELEASE_CONTRACT_FILE": str(self.contract)}

    def test_release_contract_has_explicit_unversioned_provider_identity(self):
        self.assertEqual(defaults.CONTRACT_SHA256, hashlib.sha256(self.contract.read_bytes()).hexdigest())
        result = defaults.apply(self.environment)
        self.assertEqual("provider-managed-unversioned", result["CLOUD_INFERENCE_MODEL_REVISION"])
        self.assertEqual("sha256:" + defaults.CONTRACT_SHA256, result["CLOUD_INFERENCE_MODEL_DIGEST"])

    def test_legacy_placeholders_are_replaced_without_overriding_explicit_values(self):
        legacy = dict(self.environment, CLOUD_INFERENCE_MODEL_REVISION="REQUIRED_APPROVED_META_CONTRACT_REVISION",
                      CLOUD_INFERENCE_MODEL_DIGEST="REQUIRED_SHA256_OF_META_CONTRACT_FILE")
        self.assertEqual(defaults.CONTRACT_REVISION, defaults.apply(legacy)["CLOUD_INFERENCE_MODEL_REVISION"])
        explicit = dict(self.environment, CLOUD_INFERENCE_MODEL_REVISION="approved-contract",
                        CLOUD_INFERENCE_MODEL_DIGEST="sha256:" + "1" * 64)
        self.assertEqual(explicit, defaults.apply(explicit))

    def test_worker_uses_the_same_contract_and_local_provider_is_unchanged(self):
        worker = {"OPENCONNECT_CLOUD_INFERENCE_PROVIDER": "meta-model-api", "OPENCONNECT_CLOUD_MODEL_ID": defaults.MODEL,
                  "OPENCONNECT_META_RELEASE_CONTRACT_FILE": str(self.contract)}
        result = defaults.apply(worker)
        self.assertEqual(defaults.CONTRACT_REVISION, result["OPENCONNECT_CLOUD_MODEL_REVISION"])
        self.assertEqual("sha256:" + defaults.CONTRACT_SHA256, result["OPENCONNECT_CLOUD_MODEL_DIGEST"])
        local = {"CLOUD_INFERENCE_PROVIDER": "local-gguf", "CLOUD_INFERENCE_MODEL_ID": "local-model"}
        self.assertEqual(local, defaults.apply(local))

    def test_modified_or_missing_contract_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "contract.json"
            path.write_bytes(self.contract.read_bytes() + b" ")
            with self.assertRaisesRegex(ValueError, "provider_metadata_invalid"):
                defaults.apply(dict(self.environment, OPENCONNECT_META_RELEASE_CONTRACT_FILE=str(path)))
            path.unlink()
            with self.assertRaisesRegex(ValueError, "provider_metadata_unavailable"):
                defaults.apply(dict(self.environment, OPENCONNECT_META_RELEASE_CONTRACT_FILE=str(path)))

    @unittest.skipUnless(os.name == "posix", "process replacement requires POSIX")
    def test_entrypoint_passes_normalized_metadata_without_printing_secrets(self):
        env = dict(os.environ, **self.environment, PRIVATE_FIXTURE="do-not-print-secret")
        script = ROOT / "scripts/beta/meta_defaults.py"
        child = "import os; print(os.environ['CLOUD_INFERENCE_MODEL_REVISION'])"
        result = subprocess.run([sys.executable, str(script), sys.executable, "-c", child],
                                env=env, capture_output=True, timeout=10)
        self.assertEqual(0, result.returncode)
        self.assertEqual(defaults.CONTRACT_REVISION.encode(), result.stdout.strip())
        self.assertNotIn(b"do-not-print-secret", result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
