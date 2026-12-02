import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_pki as pki


@unittest.skipUnless(os.name == "posix" and shutil.which("openssl"), "requires POSIX and OpenSSL")
class BootstrapPkiTests(unittest.TestCase):
    def test_internal_certificates_are_distinct_trusted_and_stable(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "pki"
            pki.initialize(root)
            state = root / "state"
            keys = [(state / "identities" / name / "tls.key").read_bytes() for name in pki.IDENTITIES]
            self.assertEqual(len(keys), len({hashlib.sha256(key).digest() for key in keys}))
            certs = {name: (state / "identities" / name / "tls.crt").read_bytes() for name in pki.IDENTITIES}
            for key in (state / "authorities").glob("*/ca.key"):
                self.assertEqual(0o600, key.stat().st_mode & 0o777)
            self.assertEqual(0o700, root.stat().st_mode & 0o777)
            protection = state / "identities/data-protection"
            public_key = subprocess.run(["openssl", "x509", "-in", str(protection / "tls.crt"), "-pubkey", "-noout"],
                                        check=True, capture_output=True).stdout
            public_file = Path(directory) / "public.pem"
            public_file.write_bytes(public_key)
            encrypted = subprocess.run(["openssl", "pkeyutl", "-encrypt", "-pubin", "-inkey", str(public_file),
                                        "-pkeyopt", "rsa_padding_mode:oaep", "-pkeyopt", "rsa_oaep_md:sha256"],
                                       input=b"protected-key-material", check=True, capture_output=True).stdout
            decrypted = subprocess.run(["openssl", "pkeyutl", "-decrypt", "-inkey", str(protection / "tls.key"),
                                        "-pkeyopt", "rsa_padding_mode:oaep", "-pkeyopt", "rsa_oaep_md:sha256"],
                                       input=encrypted, check=True, capture_output=True).stdout
            self.assertEqual(b"protected-key-material", decrypted)
            pki.initialize(root)
            self.assertEqual(certs, {name: (state / "identities" / name / "tls.crt").read_bytes()
                                     for name in pki.IDENTITIES})
            ca = state / "authorities" / "worker-server" / "ca.crt"
            server = state / "identities" / "inference-server" / "tls.crt"
            client = state / "identities" / "gateway-inference-client" / "tls.crt"
            bad_name = subprocess.run(["openssl", "x509", "-in", str(server), "-noout", "-checkhost", "other-worker"],
                                      capture_output=True, check=False)
            self.assertIn(b"does NOT match", bad_name.stdout)
            wrong_ca = subprocess.run(["openssl", "verify", "-CAfile", str(ca), str(client)], capture_output=True)
            self.assertNotEqual(0, wrong_ca.returncode)
            wrong_purpose = subprocess.run(["openssl", "verify", "-CAfile", str(ca), "-purpose", "sslclient", str(server)],
                                           capture_output=True)
            self.assertNotEqual(0, wrong_purpose.returncode)

    def test_missing_key_and_missing_state_fail_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "pki"
            pki.initialize(root)
            key = root / "state/identities/inference-server/tls.key"
            key.unlink()
            with self.assertRaisesRegex(ValueError, "pki_artifact_invalid"):
                pki.initialize(root)
            shutil.rmtree(root / "state")
            with self.assertRaisesRegex(ValueError, "pki_state_missing"):
                pki.initialize(root)
            self.assertFalse((root / "state").exists())

    def test_swapped_client_identity_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "pki"
            pki.initialize(root)
            identities = root / "state/identities"
            for name in ("tls.key", "tls.crt"):
                shutil.copyfile(identities / "privacy-authority-client" / name,
                                identities / "gateway-authority-client" / name)
            with self.assertRaisesRegex(ValueError, "pki_identity_name_invalid|pki_key_reused"):
                pki.initialize(root)

    def test_expiring_state_fails_without_rotating_pins(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "pki"
            pki.initialize(root)
            cert = root / "state/identities/gateway-authority-client/tls.crt"
            before = cert.read_bytes()
            with patch.object(pki, "_require_unexpired", side_effect=ValueError("pki_certificate_renewal_required")):
                with self.assertRaisesRegex(ValueError, "pki_certificate_renewal_required"):
                    pki.initialize(root)
            self.assertEqual(before, cert.read_bytes())

    def test_interrupted_creation_does_not_publish_partial_state(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "pki"
            with patch.object(pki.os, "rename", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    pki.initialize(root)
            self.assertFalse((root / "state").exists())
            pki.initialize(root)
            self.assertTrue((root / "state/identities/authority-server/tls.crt").is_file())


if __name__ == "__main__":
    unittest.main()
