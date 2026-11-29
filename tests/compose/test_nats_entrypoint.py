import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]


@unittest.skipUnless(os.name == "posix", "shell entrypoint requires POSIX")
class NatsEntrypointTests(unittest.TestCase):
    def test_reads_packaged_template_and_fails_when_missing(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            template = root / "nats.conf"
            template.write_text("user=$NATS_APP_USER\npassword=$NATS_APP_PASSWORD\n", encoding="utf-8")
            server = root / "nats-server"
            server.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
            server.chmod(0o755)
            rendered = root / "rendered.conf"
            env = dict(os.environ, PATH=str(root) + os.pathsep + os.environ["PATH"],
                       NATS_TEMPLATE_PATH=str(template), NATS_RENDERED_CONFIG=str(rendered),
                       NATS_APP_USER="service", NATS_APP_PASSWORD="test-secret",
                       NATS_BOOTSTRAP_USER="bootstrap", NATS_BOOTSTRAP_PASSWORD="bootstrap-secret")
            command = ["sh", str(ROOT / "infra/beta/nats-entrypoint.sh")]
            result = subprocess.run(command, env=env, capture_output=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("user=service\npassword=test-secret\n", rendered.read_text(encoding="utf-8"))
            self.assertNotIn(b"test-secret", result.stdout + result.stderr)
            template.unlink()
            result = subprocess.run(command, env=env, capture_output=True, timeout=10)
            self.assertNotEqual(0, result.returncode)
            self.assertIn(b"configuration template is not readable", result.stderr)


if __name__ == "__main__":
    unittest.main()
