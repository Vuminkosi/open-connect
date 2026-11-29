import os
from pathlib import Path
import sys
import tempfile
import unittest
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_pki_exports as exports
import bootstrap_pki_orchestrator as orchestrator


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "requires Linux root for ownership checks")
class BootstrapPkiOrchestratorTests(unittest.TestCase):
    def test_requires_every_service_volume_before_creating_state(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outputs = root / "outputs"
            outputs.mkdir()
            with self.assertRaisesRegex(ValueError, "pki_orchestration_volume_missing"):
                orchestrator.initialize(root / "secrets", root / "pki", outputs)
            self.assertFalse((root / "secrets").exists())
            self.assertFalse((root / "pki").exists())

    def test_initializes_all_volumes_and_preserves_existing_credentials(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outputs = root / "outputs"
            outputs.mkdir()
            roles = (*exports.ROLES, *exports.PFX_ROLES)
            for role in roles:
                (outputs / role).mkdir()
            existing = {name: str(uuid.uuid4()) for name in ("inference", "liveui", "voice")}
            orchestrator.initialize(root / "secrets", root / "pki", outputs, existing)
            revisions = {role: os.readlink(outputs / role / "current") for role in roles}
            password = (root / "secrets/state/secrets/certificate-password").read_bytes()
            self.assertEqual(existing, orchestrator.bootstrap_deployment_bindings.initialize(root / "secrets"))
            for role in roles:
                current = outputs / role / "current"
                self.assertTrue(current.is_symlink())
                self.assertNotIn("ca.key", {path.name for path in current.iterdir()})
            orchestrator.initialize(root / "secrets", root / "pki", outputs)
            self.assertEqual(revisions, {role: os.readlink(outputs / role / "current") for role in roles})
            self.assertEqual(password, (root / "secrets/state/secrets/certificate-password").read_bytes())


if __name__ == "__main__":
    unittest.main()
