import os
from pathlib import Path
import hashlib
import json
import subprocess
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

    def test_existing_pins_without_pki_are_never_replaced(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outputs = root / "outputs"
            outputs.mkdir()
            for role in (*exports.ROLES, *exports.PFX_ROLES, *exports.DATA_ROLES):
                (outputs / role).mkdir()
            with self.assertRaisesRegex(ValueError, "pki_existing_trust_import_required"):
                orchestrator.initialize(root / "secrets", root / "pki", outputs,
                                        existing_pins={"gateway-authority-client": "a" * 64})
            self.assertFalse((root / "pki").exists())
            self.assertFalse((root / "secrets").exists())

    def test_initializes_all_volumes_and_preserves_existing_credentials(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outputs = root / "outputs"
            outputs.mkdir()
            roles = (*exports.ROLES, *exports.PFX_ROLES, *exports.DATA_ROLES)
            for role in roles:
                (outputs / role).mkdir()
            existing = {name: str(uuid.uuid4()) for name in ("inference", "liveui", "voice")}
            orchestrator.initialize(root / "secrets", root / "pki", outputs, existing)
            revisions = {role: os.readlink(outputs / role / "current") for role in roles}
            password = (root / "secrets/state/secrets/certificate-password").read_bytes()
            self.assertEqual(existing, orchestrator.bootstrap_deployment_bindings.initialize(root / "secrets"))
            docs = json.loads((outputs / "docs-server/current/settings.json").read_bytes())
            app = json.loads((outputs / "app-data-protection/current/settings.json").read_bytes())
            bindings = json.loads((outputs / "deployment-bindings/current/settings.json").read_bytes())
            self.assertEqual(existing["inference"], bindings["CLOUD_INFERENCE_DEPLOYMENT_ID"])
            self.assertEqual(existing["liveui"], bindings["CLOUD_LIVEUI_DEPLOYMENT_ID"])
            self.assertEqual(existing["voice"], bindings["CLOUD_VOICE_DEPLOYMENT_ID"])
            self.assertEqual((outputs / "docs-server/current/password").read_text(),
                             docs["Kestrel"]["Certificates"]["Default"]["Password"])
            self.assertEqual((outputs / "host-privacy/current/password").read_text(),
                             app["OpenConnect"]["CloudPrivacy"]["CertificatePassword"])
            for trust in ("GatewayTrust", "WorkerTrust", "HostPrivacyTrust"):
                self.assertIs(docs["OpenConnect"]["Cloud"][trust]["Enabled"], True)
            worker_entries = docs["OpenConnect"]["Cloud"]["WorkerTrust"]["Certificates"]
            self.assertEqual([existing[name] for name in ("inference", "liveui", "voice")],
                             [entry["DeploymentId"] for entry in worker_entries])
            for name, entry in zip(("inference", "liveui", "voice"), worker_entries, strict=True):
                cert = root / "pki/state/identities" / (name + "-authority-client") / "tls.crt"
                der = subprocess.run(["openssl", "x509", "-in", str(cert), "-outform", "DER"],
                                     capture_output=True, check=True).stdout
                self.assertEqual(hashlib.sha256(der).hexdigest(), entry["ClientCertificateSha256"])
            for section, identity in (("GatewayTrust", "gateway-authority-client"),
                                      ("HostPrivacyTrust", "privacy-authority-client")):
                cert = root / "pki/state/identities" / identity / "tls.crt"
                der = subprocess.run(["openssl", "x509", "-in", str(cert), "-outform", "DER"],
                                     capture_output=True, check=True).stdout
                self.assertEqual([hashlib.sha256(der).hexdigest()],
                                 docs["OpenConnect"]["Cloud"][section]["ClientCertificateSha256"])
            for role in roles:
                current = outputs / role / "current"
                self.assertTrue(current.is_symlink())
                self.assertNotIn("ca.key", {path.name for path in current.iterdir()})
            app_ca = outputs / "app-authority-ca/current"
            self.assertEqual({"ca.crt"}, {path.name for path in app_ca.iterdir()})
            self.assertEqual((root / "pki/state/authorities/authority-server/ca.crt").read_bytes(),
                             (app_ca / "ca.crt").read_bytes())
            gateway_pin = docs["OpenConnect"]["Cloud"]["GatewayTrust"]["ClientCertificateSha256"][0]
            orchestrator.initialize(root / "secrets", root / "pki", outputs,
                                    existing_pins={"gateway-authority-client": gateway_pin})
            self.assertEqual(revisions, {role: os.readlink(outputs / role / "current") for role in roles})
            self.assertEqual(password, (root / "secrets/state/secrets/certificate-password").read_bytes())
            with self.assertRaisesRegex(ValueError, "pki_existing_pin_conflict"):
                orchestrator.initialize(root / "secrets", root / "pki", outputs,
                                        existing_pins={"gateway-authority-client": "a" * 64})
            self.assertEqual(revisions, {role: os.readlink(outputs / role / "current") for role in roles})


if __name__ == "__main__":
    unittest.main()
