from __future__ import annotations

import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from tests.compose.test_beta_compose import ROOT, build_clean_subprocess_env, build_valid_sanitized_env, write_env_file


@unittest.skipUnless(shutil.which("docker"), "Docker Compose is required")
class AttachmentTopologyTests(unittest.TestCase):
    def test_application_gateway_build_context_contains_attachment_storage_project(self) -> None:
        dockerignore = (ROOT / "site/OpenConnect.Docs.AssistantHost/Dockerfile.dockerignore").read_text(encoding="utf-8")
        self.assertIn("!src/OpenConnect.Storage.Minio/", dockerignore.splitlines())
        self.assertIn("!src/OpenConnect.Storage.Minio/**", dockerignore.splitlines())

    def test_production_attachment_storage_uses_separate_credentials_and_ordered_initialization(self) -> None:
        with tempfile.TemporaryDirectory(prefix="oc-attachment-compose-") as directory:
            base = Path(directory)
            environment = base / ".env"
            write_env_file(environment, build_valid_sanitized_env(base))
            result = subprocess.run(["docker", "compose", "--env-file", str(environment), "-f",
                str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
                cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True)
        services = json.loads(result.stdout)["services"]
        identity = services["minio-attachment-credential-init"]
        self.assertEqual("none", identity["network_mode"])
        self.assertEqual("attachment", identity["environment"]["OC_MINIO_IDENTITY_ROLE"])
        self.assertEqual("service_completed_successfully", identity["depends_on"]["minio-app-credential-init"]["condition"])
        storage = services["storage-attachment-init"]
        self.assertEqual("attachments", storage["environment"]["OC_STORAGE_PROFILE"])
        self.assertEqual("service_completed_successfully", storage["depends_on"]["storage-init"]["condition"])
        application = services["application-gateway"]
        self.assertEqual("service_completed_successfully", application["depends_on"]["storage-attachment-init"]["condition"])
        self.assertEqual("/run/openconnect-minio-attachment/access-key", application["environment"]["OPENCONNECT_MESSAGING_MINIO_ACCESS_FILE"])
        holders = {}
        for name, service in services.items():
            for mount in service.get("volumes", []):
                if mount.get("source") == "oc_beta_minio_attachment_credential":
                    holders[name] = mount.get("read_only", False)
        self.assertEqual({"minio-attachment-credential-init": False, "storage-attachment-init": True,
                          "application-gateway": True}, holders)


if __name__ == "__main__":
    unittest.main()
