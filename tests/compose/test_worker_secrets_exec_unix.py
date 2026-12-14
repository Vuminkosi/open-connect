import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]


@unittest.skipUnless(os.name == "posix", "requires POSIX process replacement")
class WorkerSecretExecTests(unittest.TestCase):
    def test_worker_receives_file_secret_without_logging_it(self):
        with tempfile.TemporaryDirectory() as directory:
            token = Path(directory) / "token"
            token.write_text("private-token-123456", encoding="ascii")
            script = ROOT / "scripts/beta/worker_secrets_exec.py"
            child = "import os; assert os.environ['OPENCONNECT_WORKER_TOKEN'] == 'private-token-123456'"
            result = subprocess.run([sys.executable, str(script), sys.executable, "-c", child],
                                    env={"OPENCONNECT_WORKER_TOKEN_FILE": str(token)}, capture_output=True, timeout=10)
            self.assertEqual(0, result.returncode)
            self.assertNotIn(b"private-token-123456", result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
