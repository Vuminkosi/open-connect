import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/beta"))
import bootstrap_acme


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "root-owned Linux volume semantics are required")
class AcmeBootstrapTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.source, self.challenge, self.output = (self.root / name for name in ("source", "challenge", "output"))
        self.challenge.mkdir(mode=0o755)

    def tearDown(self):
        self.temp.cleanup()

    def test_issue_uses_webroot_and_keeps_existing_certificate(self):
        invocations = []
        def runner(command, **kwargs):
            invocations.append((command, kwargs))
            return SimpleNamespace(returncode=0)
        with patch.object(bootstrap_acme, "publish") as publisher:
            bootstrap_acme.synchronize("example.test", self.source, self.challenge, self.output, Path("/dev/null"), runner=runner)
            bootstrap_acme.synchronize("example.test", self.source, self.challenge, self.output, Path("/dev/null"), runner=runner)
        self.assertEqual(2, len(invocations))
        command, options = invocations[0]
        self.assertIn("--webroot", command)
        self.assertIn("--keep-until-expiring", command)
        self.assertEqual("example.test", command[command.index("--cert-name") + 1])
        self.assertEqual(str(self.challenge), command[command.index("--webroot-path") + 1])
        self.assertEqual(subprocess.DEVNULL, options["stderr"])
        self.assertEqual(240, options["timeout"])
        self.assertEqual(2, publisher.call_count)

    def test_invalid_public_hostname_never_invokes_issuer(self):
        for host in ("", "127.0.0.1", "-bad.example", "example.test;echo", "example.test."):
            with self.subTest(host=host), patch.object(bootstrap_acme, "publish") as publisher:
                with self.assertRaisesRegex(ValueError, "acme_hostname_invalid"):
                    bootstrap_acme.synchronize(host, self.source, self.challenge, self.output, Path("/dev/null"))
                publisher.assert_not_called()

    def test_issuer_failure_never_publishes(self):
        with patch.object(bootstrap_acme, "publish") as publisher:
            with self.assertRaisesRegex(ValueError, "acme_issuance_failed"):
                bootstrap_acme.synchronize("example.test", self.source, self.challenge, self.output, Path("/dev/null"),
                                           runner=lambda *args, **kwargs: SimpleNamespace(returncode=1))
            publisher.assert_not_called()

    def test_explicit_legacy_import_does_not_contact_issuer(self):
        legacy = self.root / "legacy"
        legacy.mkdir()
        with patch.object(bootstrap_acme, "publish") as publisher:
            bootstrap_acme.synchronize("example.test", self.source, self.challenge, self.output, legacy,
                                       runner=lambda *args, **kwargs: self.fail("issuer called"))
            publisher.assert_called_once_with(legacy, self.output, "example.test", imported=True)


if __name__ == "__main__":
    unittest.main()
