"""Verify that the deployment can pass an explicitly selected operator identity."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]


class OperatorComposeTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("docker"), "Docker Compose is required")
    def test_production_compose_passes_operator_issuer_and_subject(self):
        environment = {key: os.environ[key] for key in ("PATH", "SYSTEMROOT", "USERPROFILE", "HOME", "APPDATA",
            "LOCALAPPDATA", "PROGRAMFILES", "DOCKER_CONFIG") if key in os.environ}
        environment.update({
            "CLOUD_OIDC_AUTHORITY": "https://accounts.google.com",
            "CLOUD_OIDC_CLIENT_ID": "fixture-client",
            "CLOUD_OIDC_CLIENT_SECRET": "fixture-secret",
            "CLOUD_OPERATOR_ISSUER": "https://accounts.google.com",
            "CLOUD_OPERATOR_SUBJECT": "fixture-subject",
            "OC_BETA_PUBLIC_HOST": "example.test",
            "OC_BETA_META_API_KEY_FILE": "./fixture-meta-key",
            "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED": "true",
            "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED": "true",
        })
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "empty.env"
            env_file.write_text("", encoding="utf-8")
            result = subprocess.run(
                ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
                 "config", "--format", "json"],
                cwd=ROOT, env=environment, capture_output=True, text=True, check=False,
            )
            environment["CLOUD_OPERATOR_ISSUER"] = ""
            environment["CLOUD_OPERATOR_SUBJECT"] = ""
            default_result = subprocess.run(
                ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
                 "config", "--format", "json"],
                cwd=ROOT, env=environment, capture_output=True, text=True, check=False,
            )
            environment.pop("OC_BETA_META_API_KEY_FILE")
            environment["OpenConnect__ApiKey"] = "fixture-meta-key"
            direct_key_result = subprocess.run(
                ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
                 "config", "--format", "json"],
                cwd=ROOT, env=environment, capture_output=True, text=True, check=False,
            )
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(0, default_result.returncode, default_result.stderr)
        self.assertEqual(0, direct_key_result.returncode, direct_key_result.stderr)
        docs = json.loads(result.stdout)["services"]["documentation-site"]["environment"]
        self.assertEqual("https://accounts.google.com", docs["OpenConnect__Cloud__Operators__0__Issuer"])
        self.assertEqual("fixture-subject", docs["OpenConnect__Cloud__Operators__0__Subject"])
        default_docs = json.loads(default_result.stdout)["services"]["documentation-site"]["environment"]
        self.assertEqual("https://accounts.google.com", default_docs["OpenConnect__Cloud__Operators__0__Issuer"])
        self.assertEqual("", default_docs["OpenConnect__Cloud__Operators__0__Subject"])
        initializer = json.loads(direct_key_result.stdout)["services"]["meta-key-init"]
        self.assertEqual("fixture-meta-key", initializer["environment"]["OPENCONNECT_META_API_KEY"])
        self.assertEqual("", initializer["environment"]["OPENCONNECT_META_KEY_FILE_SELECTED"])


if __name__ == "__main__":
    unittest.main()
