import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]


@unittest.skipUnless(os.name == "posix" and shutil.which("openssl"), "Linux and OpenSSL are required")
class PreflightCertificateHostnameTests(unittest.TestCase):
    def test_preflight_rejects_dns_and_ip_mismatches(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            subprocess.run([
                "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                "-subj", "/CN=example.test", "-addext", "subjectAltName=DNS:example.test,IP:127.0.0.1",
                "-keyout", str(root / "server.key"), "-out", str(root / "server.crt"),
            ], capture_output=True, check=True, timeout=30)
            env_file = root / "environment"
            message = "server certificate does not match OC_BETA_PUBLIC_HOST"
            for host, matches in (("example.test", True), ("wrong.test", False),
                                  ("127.0.0.1", True), ("127.0.0.2", False)):
                env_file.write_text(f"OC_BETA_EDGE_TLS_DIR={root}\nOC_BETA_PUBLIC_HOST={host}\n", encoding="utf-8")
                result = subprocess.run(["sh", str(ROOT / "scripts/beta/preflight.sh"), "--env-file", str(env_file)],
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(not matches, message in result.stderr, (host, result.stderr))


if __name__ == "__main__":
    unittest.main()
