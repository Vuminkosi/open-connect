import hashlib
import ast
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

    def test_kokoro_metadata_matches_the_pinned_worker_and_rejects_mismatch(self):
        def assignments(path):
            tree = ast.parse(path.read_text(encoding="utf-8"))
            return {node.targets[0].id: node.value.value for node in tree.body
                    if isinstance(node, ast.Assign) and len(node.targets) == 1
                    and isinstance(node.targets[0], ast.Name) and isinstance(node.value, ast.Constant)}

        worker = ROOT / "workers/kokoro/src/openconnect_kokoro"
        engine = assignments(worker / "engine.py")
        provision = assignments(worker / "provision_local.py")
        self.assertEqual(engine["MODEL_ID"], defaults.KOKORO_MODEL)
        self.assertEqual("sha256:" + engine["MODEL_SHA256"], defaults.KOKORO_DIGEST)
        self.assertEqual(provision["MODEL_REVISION"], defaults.KOKORO_REVISION)
        for model, revision, digest in (
            ("OC_KOKORO_MODEL", "OC_KOKORO_MODEL_REVISION", "OC_KOKORO_MODEL_DIGEST"),
            ("CLOUD_VOICE_MODEL_ID", "CLOUD_VOICE_MODEL_REVISION", "CLOUD_VOICE_MODEL_DIGEST"),
        ):
            env = {model: defaults.KOKORO_MODEL, revision: "REQUIRED_KOKORO_PINNED_REVISION",
                   digest: "REQUIRED_KOKORO_ASSET_SHA256"}
            result = defaults.apply(env)
            self.assertEqual(defaults.KOKORO_REVISION, result[revision])
            self.assertEqual(defaults.KOKORO_DIGEST, result[digest])
            with self.assertRaisesRegex(ValueError, "provider_metadata_invalid"):
                defaults.apply(dict(env, **{revision: "different-revision"}))
            with self.assertRaisesRegex(ValueError, "provider_metadata_invalid"):
                defaults.apply(dict(env, **{digest: "sha256:" + "1" * 64}))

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

    def test_cloud_voice_screen_transcription_fingerprint_defaults_match_worker(self):
        env = {
            "CLOUD_VOICE_SCREEN_MODEL_ID": defaults.TRANSCRIPTION_MODEL,
            "CLOUD_VOICE_SCREEN_MODEL_REVISION": "",
            "CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT": "",
        }
        result = defaults.apply(env)
        self.assertEqual(defaults.TRANSCRIPTION_REVISION, result["CLOUD_VOICE_SCREEN_MODEL_REVISION"])
        self.assertEqual(defaults.TRANSCRIPTION_FINGERPRINT, result["CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT"])
        self.assertEqual(64, len(result["CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT"]))
        explicit = dict(env, CLOUD_VOICE_SCREEN_MODEL_REVISION=defaults.TRANSCRIPTION_REVISION,
                        CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT="b" * 64)
        self.assertEqual("b" * 64, defaults.apply(explicit)["CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT"])


if __name__ == "__main__":
    unittest.main()
