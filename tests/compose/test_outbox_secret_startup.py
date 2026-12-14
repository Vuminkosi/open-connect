import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
ASSEMBLY = ROOT / "src/OpenConnect.WorkerHosts.Outbox/bin/Debug/net10.0/OpenConnect.WorkerHosts.Outbox.dll"


class OutboxSecretStartupTests(unittest.TestCase):
    def run_host(self, postgres, nats):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pg_path, nats_path = root / "pg", root / "nats"
            pg_path.write_text(postgres, encoding="ascii")
            nats_path.write_text(nats, encoding="ascii")
            env = dict(os.environ, OPENCONNECT_POSTGRES_PASSWORD_FILE=str(pg_path),
                       OPENCONNECT_NATS_PASSWORD_FILE=str(nats_path), OPENCONNECT_NATS_USER="openconnect_app",
                       WorkerHosts__Outbox__ConnectionString="Host=127.0.0.1;Database=test;Username=test",
                       WorkerHosts__Outbox__NatsUrl="nats://127.0.0.1:4222")
            return subprocess.run(["dotnet", str(ASSEMBLY)], env=env, capture_output=True, text=True, timeout=20)

    def test_generated_identity_cannot_conflict_with_explicit_configuration(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "tenant"
            path.write_text("01ARZ3NDEKTSV4RRFFQ69G5FAV", encoding="ascii")
            env = dict(os.environ, OPENCONNECT_OUTBOX_TENANT_FILE=str(path),
                       WorkerHosts__Outbox__TenantUlid="01ARZ3NDEKTSV4RRFFQ69G5FAW")
            env.pop("OPENCONNECT_POSTGRES_PASSWORD_FILE", None)
            env.pop("OPENCONNECT_NATS_PASSWORD_FILE", None)
            result = subprocess.run(["dotnet", str(ASSEMBLY)], env=env, capture_output=True, text=True, timeout=20)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("outbox_identity_conflict", result.stdout + result.stderr)

    def test_invalid_postgres_file_blocks_startup_without_disclosing_secret(self):
        secret = "sensitive invalid password"
        result = self.run_host(secret, "validnatssecret")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("postgres_secret_invalid", result.stdout + result.stderr)
        self.assertNotIn(secret, result.stdout + result.stderr)

    def test_invalid_nats_file_blocks_startup_after_postgres_file_was_loaded(self):
        secret = "sensitive invalid nats secret"
        result = self.run_host("validpostgressecret", secret)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("nats_secret_invalid", result.stdout + result.stderr)
        self.assertNotIn(secret, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
