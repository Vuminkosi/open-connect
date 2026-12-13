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
            "OpenConnect__Meta__ApiKey": "fixture-meta-key",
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
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(0, default_result.returncode, default_result.stderr)
        docs = json.loads(result.stdout)["services"]["documentation-site"]["environment"]
        self.assertEqual("https://accounts.google.com", docs["OpenConnect__Cloud__Operators__0__Issuer"])
        self.assertEqual("fixture-subject", docs["OpenConnect__Cloud__Operators__0__Subject"])
        default_docs = json.loads(default_result.stdout)["services"]["documentation-site"]["environment"]
        self.assertEqual("https://accounts.google.com", default_docs["OpenConnect__Cloud__Operators__0__Issuer"])
        self.assertEqual("", default_docs["OpenConnect__Cloud__Operators__0__Subject"])
        initializer = json.loads(result.stdout)["services"]["meta-key-init"]
        self.assertEqual("fixture-meta-key", initializer["environment"]["OPENCONNECT_META_API_KEY"])
        self.assertNotIn("OPENCONNECT_META_KEY_FILE_SELECTED", initializer["environment"])
        self.assertFalse(any(mount["target"] == "/input/api-key" for mount in initializer["volumes"]))
        output = next(mount for mount in initializer["volumes"] if mount["target"] == "/bootstrap-meta-key")
        self.assertEqual("volume", output["type"])
        self.assertEqual("oc_beta_meta_api_key", output["source"])

    @unittest.skipUnless(shutil.which("docker"), "Docker Compose is required")
    def test_production_template_resolves_with_external_values_only(self):
        environment = {key: os.environ[key] for key in ("PATH", "SYSTEMROOT", "USERPROFILE", "HOME", "APPDATA",
            "LOCALAPPDATA", "PROGRAMFILES", "DOCKER_CONFIG") if key in os.environ}
        values = {
            "OC_BETA_PUBLIC_HOST": "example.test",
            "OpenConnect__Meta__ApiKey": "fixture-meta-key",
            "CLOUD_OIDC_AUTHORITY": "https://accounts.google.com",
            "CLOUD_OIDC_CLIENT_ID": "fixture-client",
            "CLOUD_OIDC_CLIENT_SECRET": "fixture-secret",
            "CLOUD_OPERATOR_SUBJECT": "fixture-subject",
            "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED": "true",
            "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED": "true",
        }
        lines = (ROOT / ".env.beta-prod.example").read_text(encoding="utf-8").splitlines()
        assignments = [line.split("=", 1) for line in lines
                       if line.strip() and not line.lstrip().startswith("#") and "=" in line]
        configured = "\n".join(f"{name.strip()}={values.get(name.strip(), value)}"
                               for name, value in assignments) + "\n"
        if "OpenConnect__Meta__ApiKey" not in {name.strip() for name, _ in assignments}:
            configured += "OpenConnect__Meta__ApiKey=fixture-meta-key\n"
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / ".env"
            env_file.write_text(configured, encoding="utf-8")
            result = subprocess.run(
                ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
                 "config", "--format", "json"], cwd=ROOT, env=environment, capture_output=True, text=True, check=False,
            )
        self.assertEqual(0, result.returncode, result.stderr)
        services = json.loads(result.stdout)["services"]
        initializer = services["meta-key-init"]
        self.assertEqual("fixture-meta-key", initializer["environment"]["OPENCONNECT_META_API_KEY"])
        self.assertNotIn("OPENCONNECT_META_KEY_FILE_SELECTED", initializer["environment"])
        self.assertFalse(any(mount["target"] == "/input/api-key" for mount in initializer["volumes"]))
        output = next(mount for mount in initializer["volumes"] if mount["target"] == "/bootstrap-meta-key")
        self.assertEqual("volume", output["type"])
        self.assertEqual("oc_beta_meta_api_key", output["source"])
        self.assertEqual("fixture-subject", services["documentation-site"]["environment"]["OpenConnect__Cloud__Operators__0__Subject"])


if __name__ == "__main__":
    unittest.main()
