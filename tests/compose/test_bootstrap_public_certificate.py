import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/beta"))
import bootstrap_public_certificate as public_certificate

SYSTEM_CA_BUNDLE = Path("/etc/ssl/certs/ca-certificates.crt")


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "root-owned Linux volume semantics are required")
class PublicCertificatePublicationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.source = self.root / "source"
        self.output = self.root / "output"
        self.host = "example.test"
        self.live = self.source / "live" / self.host
        self.live.mkdir(parents=True)
        self.ca = self.root / "ca.crt"
        self.ca_key = self.root / "ca.key"
        self._run("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-subj", "/CN=Test CA",
                  "-addext", "basicConstraints=critical,CA:TRUE", "-keyout", str(self.ca_key), "-out", str(self.ca))
        self.issue("example.test")

    def tearDown(self):
        self.temp.cleanup()

    def _run(self, *args):
        subprocess.run(["openssl", *args], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=30)

    def issue(self, hostname, usage="serverAuth"):
        key, request, cert = self.live / "privkey.pem", self.root / "request.csr", self.live / "fullchain.pem"
        extensions = self.root / "extensions"
        extensions.write_text(f"subjectAltName=DNS:{hostname}\nextendedKeyUsage={usage}\n", encoding="ascii")
        self._run("req", "-new", "-newkey", "rsa:2048", "-nodes", "-subj", f"/CN={hostname}",
                  "-keyout", str(key), "-out", str(request))
        self._run("x509", "-req", "-in", str(request), "-CA", str(self.ca), "-CAkey", str(self.ca_key),
                  "-CAcreateserial", "-days", "2", "-extfile", str(extensions), "-out", str(cert))

    def publish(self):
        public_certificate.publish(self.source, self.output, self.host, ca_bundle=self.ca, group=os.getgid())

    def create_ca(self, name):
        certificate, key = self.root / f"{name}.crt", self.root / f"{name}.key"
        self._run("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-subj", f"/CN={name}",
                  "-addext", "basicConstraints=critical,CA:TRUE", "-keyout", str(key), "-out", str(certificate))
        return certificate

    def imported(self, name="imported", ca=None):
        directory = self.root / name
        directory.mkdir()
        (directory / "server.crt").write_bytes((self.live / "fullchain.pem").read_bytes())
        (directory / "server.key").write_bytes((self.live / "privkey.pem").read_bytes())
        if ca is not None:
            (directory / "ca.crt").write_bytes(ca.read_bytes())
        return directory

    def publish_imported(self, directory, **options):
        public_certificate.publish(directory, self.output, self.host, group=os.getgid(), imported=True, **options)

    def publish_acme(self, **options):
        public_certificate.publish(self.source, self.output, self.host, group=os.getgid(), **options)

    def test_warm_reuse_and_invalid_renewal_preserve_current(self):
        self.publish()
        link = os.readlink(self.output / "current")
        self.assertEqual(0o440, (self.output / "current/server.key").stat().st_mode & 0o777)
        self.publish()
        self.assertEqual(link, os.readlink(self.output / "current"))
        self.issue("wrong.test")
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish()
        self.assertEqual(link, os.readlink(self.output / "current"))

    def test_valid_renewal_switches_atomically_and_keeps_previous_release(self):
        self.publish()
        previous = os.readlink(self.output / "current")
        self.issue(self.host)
        self.publish()
        current = os.readlink(self.output / "current")
        self.assertNotEqual(previous, current)
        self.assertTrue((self.output / previous / "server.key").is_file())
        self.assertEqual(0o440, (self.output / current / "server.key").stat().st_mode & 0o777)

    def test_tampered_cached_permissions_fail_closed(self):
        self.publish()
        (self.output / "current/server.key").chmod(0o444)
        with self.assertRaisesRegex(ValueError, "public_certificate_output_invalid"):
            self.publish()

    def test_existing_public_certificate_can_be_imported(self):
        legacy = self.root / "legacy"
        legacy.mkdir()
        (legacy / "server.crt").write_bytes((self.live / "fullchain.pem").read_bytes())
        (legacy / "server.key").write_bytes((self.live / "privkey.pem").read_bytes())
        public_certificate.publish(legacy, self.output, self.host, ca_bundle=self.ca, group=os.getgid(), imported=True)
        self.assertTrue((self.output / "current/server.key").is_file())

    def test_mismatched_private_key_is_rejected(self):
        self._run("genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
                  "-out", str(self.live / "privkey.pem"))
        with self.assertRaisesRegex(ValueError, "public_certificate_key_mismatch"):
            self.publish()
        self.assertFalse((self.output / "current").exists())

    def test_client_only_certificate_is_rejected(self):
        self.issue(self.host, usage="clientAuth")
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish()
        self.assertFalse((self.output / "current").exists())

    def test_untrusted_issuer_is_rejected(self):
        self.ca.write_text("invalid trust anchor", encoding="ascii")
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish()
        self.assertFalse((self.output / "current").exists())

    def test_symlink_escape_is_rejected(self):
        (self.live / "privkey.pem").unlink()
        (self.live / "privkey.pem").symlink_to(self.ca_key)
        with self.assertRaisesRegex(ValueError, "public_certificate_source_invalid"):
            self.publish()

    def test_imported_certificate_with_directory_ca_publishes(self):
        directory = self.imported(ca=self.ca)
        self.publish_imported(directory)
        self.assertEqual(0o440, (self.output / "current/server.key").stat().st_mode & 0o777)

    def test_explicit_ca_bundle_overrides_directory_ca(self):
        directory = self.imported(ca=self.ca)
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish_imported(directory, ca_bundle=SYSTEM_CA_BUNDLE)
        self.assertFalse((self.output / "current").exists())

    def test_acme_mode_ignores_directory_ca(self):
        (self.source / "ca.crt").write_bytes(self.ca.read_bytes())
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish_acme()
        self.assertFalse((self.output / "current").exists())

    def test_imported_certificate_with_wrong_directory_ca_fails_closed(self):
        directory = self.imported(ca=self.create_ca("Wrong-CA"))
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish_imported(directory)
        self.assertFalse((self.output / "current").exists())

    def test_imported_certificate_without_directory_ca_fails_closed(self):
        with self.assertRaisesRegex(ValueError, "public_certificate_validation_failed"):
            self.publish_imported(self.imported())
        self.assertFalse((self.output / "current").exists())

    def test_symlinked_directory_ca_is_rejected(self):
        directory = self.imported()
        (directory / "ca.crt").symlink_to(self.ca)
        with self.assertRaisesRegex(ValueError, "public_certificate_source_invalid"):
            self.publish_imported(directory)
        self.assertFalse((self.output / "current").exists())

    def test_oversized_directory_ca_is_rejected(self):
        directory = self.imported()
        (directory / "ca.crt").write_bytes(b"0" * 131073)
        with self.assertRaisesRegex(ValueError, "public_certificate_source_invalid"):
            self.publish_imported(directory)
        self.assertFalse((self.output / "current").exists())


if __name__ == "__main__":
    unittest.main()
