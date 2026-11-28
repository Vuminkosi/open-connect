"""Verification tests for the canonical Production Beta Compose topology (Task G1)."""

from __future__ import annotations

import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
COMPOSE_FILE = ROOT / "docker-compose-beta.yml"
ENV_EXAMPLE_FILE = ROOT / ".env.beta.example"

REQUIRED_DEFAULT_SERVICES = {
    "edge",
    "waf",
    "worker-tls",
    "documentation-site",
    "application-gateway",
    "cloud-gateway",
    "postgres",
    "cloud-migrate",
    "application-migrate",
    "nats",
    "broker-init",
    "outbox-dispatcher",
    "worker-inference",
    "worker-liveui",
    "worker-transcription",
    "worker-realtime-voice",
    "worker-kokoro",
    "worker-security",
    "worker-imessaging",
    "minio",
    "minio-volume-init",
    "storage-init",
    "clamav",
    "document-volume-init",
    "worker-document",
    "inference-model-init",
    "liveui-model-init",
    "transcription-model-init",
    "kokoro-model-init",
    "security-model-init",
    "document-model-init",
    "realtime-voice-model-init",
    "telemetry",
}

SERVING_MODEL_WORKERS = {
    "worker-inference": "oc_beta_inference_models",
    "worker-liveui": "oc_beta_liveui_models",
    "worker-transcription": "oc_beta_transcription_models",
    "worker-realtime-voice": "oc_beta_realtime_voice_models",
    "worker-kokoro": "oc_beta_kokoro_models",
    "worker-security": "oc_beta_security_models",
    "worker-document": "oc_beta_document_models",
}

LONGRUNNING_SERVICES = {
    "edge",
    "waf",
    "worker-tls",
    "documentation-site",
    "application-gateway",
    "cloud-gateway",
    "postgres",
    "nats",
    "outbox-dispatcher",
    "worker-inference",
    "worker-liveui",
    "worker-transcription",
    "worker-realtime-voice",
    "worker-kokoro",
    "worker-security",
    "worker-imessaging",
    "minio",
    "clamav",
    "worker-document",
    "telemetry",
}

ROOT_INIT_SERVICES = {"minio-volume-init", "document-volume-init"}

REQUIRED_PERSISTENT_VOLUMES = {
    "oc_beta_postgres_data",
    "oc_beta_nats_data",
    "oc_beta_minio_data",
    "oc_beta_docs_keys",
    "oc_beta_app_keys",
    "oc_beta_clamav_database",
    "oc_beta_inference_models",
    "oc_beta_liveui_models",
    "oc_beta_transcription_models",
    "oc_beta_kokoro_models",
    "oc_beta_security_models",
    "oc_beta_document_models",
    "oc_beta_realtime_voice_models",
}


def build_valid_sanitized_env(base_dir: Path) -> dict[str, str]:
    """Return a syntactically valid, non-placeholder env dict for Compose config rendering."""
    secret_dirs = {}
    for name in (
        "edge-tls",
        "docs-tls",
        "worker-tls",
        "host-privacy",
        "imessaging",
        "cloud-gateway",
        "inference-worker",
        "liveui-worker",
    ):
        d = base_dir / name
        d.mkdir(parents=True, exist_ok=True)
        secret_dirs[name] = str(d)

    init_cfg = base_dir / "init.json"
    init_cfg.write_text("{}", encoding="utf-8")
    serve_cfg = base_dir / "serve.json"
    serve_cfg.write_text("{}", encoding="utf-8")

    return {
        "OC_BETA_IMAGE_TAG": "beta-20261128",
        "OC_BETA_PUBLIC_HOST": "beta.openconnect.internal",
        "OC_BETA_REGION": "eu-west-1",
        "OC_BETA_HTTP_PORT": "80",
        "OC_BETA_HTTPS_PORT": "443",
        "OC_BETA_PRIVACY_MODE": "strict-local",
        "OC_MODEL_DEVICE": "cpu",
        "OC_BETA_EDGE_TLS_DIR": secret_dirs["edge-tls"],
        "OC_BETA_DOCS_TLS_DIR": secret_dirs["docs-tls"],
        "OC_BETA_WORKER_TLS_DIR": secret_dirs["worker-tls"],
        "OC_BETA_HOST_PRIVACY_SECRETS_DIR": secret_dirs["host-privacy"],
        "OC_BETA_IMESSAGING_SECRETS_DIR": secret_dirs["imessaging"],
        "CLOUD_GATEWAY_SECRETS_DIR": secret_dirs["cloud-gateway"],
        "CLOUD_INFERENCE_WORKER_SECRETS_DIR": secret_dirs["inference-worker"],
        "CLOUD_LIVEUI_WORKER_SECRETS_DIR": secret_dirs["liveui-worker"],
        "POSTGRES_DB": "openconnect",
        "POSTGRES_CLOUD_DB": "openconnect_cloud",
        "POSTGRES_APP_DB": "openconnect_app",
        "POSTGRES_USER": "oc_beta_pg",
        "POSTGRES_PASSWORD": "K9v2mP7qR4xL8nW3zB6tY1cF",
        "NATS_APP_USER": "oc_beta_app",
        "NATS_APP_PASSWORD": "J4p8sT2wV6yN9mK3qR7xL5cD",
        "NATS_BOOTSTRAP_USER": "oc_beta_bootstrap",
        "NATS_BOOTSTRAP_PASSWORD": "H7m3kQ9vX2bN5pL8wT4rZ6yF",
        "OC_MINIO_ROOT_USER": "oc_beta_minio_root",
        "OC_MINIO_ROOT_PASSWORD": "M5n8rV2xK9pQ4tL7wB3zY6cJ",
        "OC_STORAGE_BOOTSTRAP_ACCESS_KEY": "oc_beta_storage_app",
        "OC_STORAGE_BOOTSTRAP_SECRET_KEY": "P3q7wN9mK2vX5bT8rL4zY6cH",
        "OPENCONNECT_WORKER_TOKEN": "W8r4kM2pN9vX6tQ3bL7zY5cJ",
        "OPENCONNECT_WORKER_SIGNING_KEY": "S6t2nP9kM4vX8rQ3bL7zY5cW",
        "OPENCONNECT_SCAN_TOKEN": "C9v3mK7pN2xQ8tR4bL6zY5cM",
        "LIVEUI_WORKER_TOKEN": "L4p8kN2mV9xQ6tR3bW7zY5cK",
        "CLOUD_DOCS_TLS_CERTIFICATE_PASSWORD": "D7m2pK9vN4xQ8tR3bL6zY5cT",
        "CLOUD_HOST_PRIVACY_PFX_PASSWORD": "F5n9kM3pV7xQ2tR8bL4zY6cP",
        "CLOUD_FINGERPRINT_ACTIVE_KEY_ID": "fp-key-2026-11",
        "CLOUD_GATEWAY_TRUST_ENABLED": "true",
        "CLOUD_GATEWAY_TRUST_CERT_SHA256": "11" * 32,
        "CLOUD_WORKER_TRUST_ENABLED": "true",
        "CLOUD_WORKER_TRUST_CERT_SHA256": "22" * 32,
        "CLOUD_HOST_PRIVACY_TRUST_ENABLED": "true",
        "CLOUD_HOST_PRIVACY_CERT_SHA256": "33" * 32,
        "CLOUD_OIDC_ENABLED": "true",
        "CLOUD_OIDC_AUTHORITY": "https://id.openconnect.internal",
        "CLOUD_OIDC_CLIENT_ID": "openconnect-beta-portal",
        "CLOUD_OIDC_CLIENT_SECRET": "O3v7mK9pN4xQ2tR8bL6zY5cG",
        "OPENCONNECT_REASONING_ENDPOINT": "https://api.reasoning.internal/v1",
        "OPENCONNECT_REASONING_MODEL": "reasoning-tool-model-v1",
        "OPENCONNECT_REASONING_API_KEY": "R9m4kP7vN2xQ8tL3bW6zY5cV",
        "CLOUD_INFERENCE_EXECUTION_ENABLED": "true",
        "CLOUD_INFERENCE_TOKENIZER_ENABLED": "true",
        "CLOUD_INFERENCE_DEPLOYMENT_ID": "beta-inference-01",
        "CLOUD_INFERENCE_MODEL_ID": "org/inference-gguf",
        "CLOUD_INFERENCE_MODEL_REVISION": "rev-inf-001",
        "CLOUD_INFERENCE_MODEL_DIGEST": "44" * 32,
        "CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED": "true",
        "CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED": "true",
        "OC_BETA_INFERENCE_INIT_CONFIG": str(init_cfg),
        "CLOUD_LIVEUI_EXECUTION_ENABLED": "true",
        "CLOUD_LIVEUI_METERED_ENABLED": "true",
        "CLOUD_LIVEUI_DEPLOYMENT_ID": "beta-liveui-01",
        "CLOUD_LIVEUI_MODEL_ID": "bartowski/Qwen_Qwen3-0.6B-GGUF",
        "CLOUD_LIVEUI_MODEL_REVISION": "60b85c0e3d8fe0f6474f406922a26d12aca4550d",
        "CLOUD_LIVEUI_MODEL_SHA256": "9acfc1e001311f34b4252001b626f2e466d592a42065f66571bff3790d4e1b14",
        "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED": "true",
        "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED": "true",
        "OC_BETA_TRANSCRIPTION_BACKEND": "faster-whisper",
        "OC_TRANSCRIPTION_MODEL_REVISION": "rev-stt-001",
        "OC_TRANSCRIPTION_MODEL_DIGEST": "55" * 32,
        "OC_BETA_TRANSCRIPTION_INIT_CONFIG": str(init_cfg),
        "CLOUD_VOICE_EXECUTION_ENABLED": "true",
        "CLOUD_VOICE_DEPLOYMENT_ID": "beta-voice-01",
        "OC_KOKORO_MODEL_REVISION": "rev-kokoro-001",
        "OC_KOKORO_MODEL_DIGEST": "66" * 32,
        "OC_BETA_KOKORO_INIT_CONFIG": str(init_cfg),
        "OC_SECURITY_RULES_ENABLED": "true",
        "OC_SECURITY_MALWARE_ENABLED": "true",
        "OC_SECURITY_MODEL_REVISION": "rev-sec-001",
        "OC_SECURITY_MODEL_DIGEST": "77" * 32,
        "OC_BETA_SECURITY_INIT_CONFIG": str(init_cfg),
        "OC_IMESSAGING_ENABLED": "true",
        "OC_DOCUMENT_ENABLED": "true",
        "OC_DOCUMENT_ANALYZE_ENABLED": "true",
        "OC_DOCUMENT_MODEL_REVISION": "rev-doc-001",
        "OC_DOCUMENT_MODEL_DIGEST": "88" * 32,
        "OC_BETA_DOCUMENT_INIT_CONFIG": str(init_cfg),
        "OC_BETA_DOCUMENT_SERVE_CONFIG": str(serve_cfg),
    }


def write_env_file(path: Path, values: dict[str, str]) -> None:
    lines = [f"{k}={v}" for k, v in values.items()]
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def build_clean_subprocess_env() -> dict[str, str]:
    strip_prefixes = (
        "OC_",
        "CLOUD_",
        "POSTGRES_",
        "NATS_",
        "OPENCONNECT_",
        "LIVEUI_",
        "ASPNETCORE_",
        "TRANSCRIPTION_",
        "KOKORO_",
    )
    return {
        k: v
        for k, v in os.environ.items()
        if not k.upper().startswith(strip_prefixes)
    }


@unittest.skipUnless(shutil.which("docker"), "Docker Compose is required")
class BetaComposeTopologyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls._tmpdir = tempfile.TemporaryDirectory(prefix="oc-beta-compose-test-")
        cls._tmp_path = Path(cls._tmpdir.name)
        cls._env_values = build_valid_sanitized_env(cls._tmp_path)
        cls._env_file = cls._tmp_path / ".env.beta.test"
        write_env_file(cls._env_file, cls._env_values)

        clean_env = build_clean_subprocess_env()
        default_res = subprocess.run(
            [
                "docker",
                "compose",
                "--env-file",
                str(cls._env_file),
                "-f",
                str(COMPOSE_FILE),
                "config",
                "--format",
                "json",
            ],
            cwd=ROOT,
            env=clean_env,
            capture_output=True,
            text=True,
            check=True,
        )
        cls.default_config = json.loads(default_res.stdout)

        all_profiles_res = subprocess.run(
            [
                "docker",
                "compose",
                "--env-file",
                str(cls._env_file),
                "-f",
                str(COMPOSE_FILE),
                "--profile",
                "*",
                "config",
                "--format",
                "json",
            ],
            cwd=ROOT,
            env=clean_env,
            capture_output=True,
            text=True,
            check=True,
        )
        cls.all_config = json.loads(all_profiles_res.stdout)
        cls.raw_compose = COMPOSE_FILE.read_text(encoding="utf-8")

    @classmethod
    def tearDownClass(cls) -> None:
        cls._tmpdir.cleanup()

    def test_required_services_present_in_default_graph(self) -> None:
        default_services = set(self.default_config["services"].keys())
        missing = REQUIRED_DEFAULT_SERVICES - default_services
        self.assertFalse(missing, f"Missing required services in default graph: {sorted(missing)}")

        for name in REQUIRED_DEFAULT_SERVICES:
            svc = self.default_config["services"][name]
            self.assertFalse(svc.get("profiles"), f"Required service '{name}' must not be hidden behind profiles")

        # Only beta-acceptance uses the test profile.
        self.assertNotIn("beta-acceptance", default_services)
        self.assertIn("beta-acceptance", self.all_config["services"])
        self.assertEqual(["test"], self.all_config["services"]["beta-acceptance"].get("profiles"))

    def test_no_test_mode_fake_engine_or_dev_placeholders(self) -> None:
        forbidden_patterns = [
            r"OC_TEST_MODE\s*:\s*[\"']?true",
            r"local-fake",
            r"openconnect_dev_password",
            r"e2e-test-token-do-not-use-in-prod",
            r"e2e-worker-token-do-not-use-in-prod",
            r"ASPNETCORE_ENVIRONMENT\s*:\s*Development",
            r"OPENCONNECT_FAKE_ENGINE\s*:\s*[\"']?1",
            r"/var/run/docker\.sock",
        ]
        for pattern in forbidden_patterns:
            self.assertIsNone(
                re.search(pattern, self.raw_compose, re.IGNORECASE),
                f"Forbidden pattern '{pattern}' found in docker-compose-beta.yml",
            )

        for name, svc in self.all_config["services"].items():
            env = svc.get("environment") or {}
            self.assertNotEqual("true", str(env.get("OC_TEST_MODE", "")).lower(), f"{name} enables OC_TEST_MODE")
            self.assertNotEqual("1", str(env.get("OPENCONNECT_FAKE_ENGINE", "")), f"{name} enables fake engine")
            self.assertNotEqual("local-fake", str(env.get("TRANSCRIPTION_BACKEND", "")).lower(), f"{name} uses local-fake")
            self.assertNotEqual("development", str(env.get("ASPNETCORE_ENVIRONMENT", "")).lower(), f"{name} uses Development")

    def test_only_edge_exposes_host_ports(self) -> None:
        for name, svc in self.all_config["services"].items():
            ports = svc.get("ports") or []
            if name == "edge":
                self.assertTrue(ports, "edge must publish public HTTP/HTTPS ports")
            else:
                self.assertFalse(ports, f"Non-edge service '{name}' must not publish host ports: {ports}")

    def test_nats_has_auth_config_and_persistent_jetstream_volume(self) -> None:
        nats_svc = self.default_config["services"]["nats"]
        env = nats_svc.get("environment") or {}
        for var in ("NATS_APP_USER", "NATS_APP_PASSWORD", "NATS_BOOTSTRAP_USER", "NATS_BOOTSTRAP_PASSWORD"):
            self.assertTrue(env.get(var), f"nats must configure {var}")

        volumes = nats_svc.get("volumes") or []
        targets = {v.get("target") for v in volumes}
        self.assertIn("/data", targets, "nats must mount persistent JetStream store_dir at /data")
        self.assertIn("/etc/nats/nats.template.conf", targets, "nats must mount infra/beta/nats.conf")
        self.assertIn("/etc/nats/nats-entrypoint.sh", targets, "nats must mount infra/beta/nats-entrypoint.sh")

        nats_conf_text = (ROOT / "infra" / "beta" / "nats.conf").read_text(encoding="utf-8")
        self.assertIn("authorization", nats_conf_text)
        self.assertIn("jetstream", nats_conf_text)
        self.assertIn('store_dir: "/data"', nats_conf_text)

    def test_persistent_volumes_and_readonly_serving_model_caches(self) -> None:
        declared_volumes = set((self.default_config.get("volumes") or {}).keys())
        missing = REQUIRED_PERSISTENT_VOLUMES - declared_volumes
        self.assertFalse(missing, f"Missing declared persistent volumes: {sorted(missing)}")

        for worker_name, expected_vol in SERVING_MODEL_WORKERS.items():
            svc = self.default_config["services"][worker_name]
            mounts = svc.get("volumes") or []
            model_mounts = [m for m in mounts if m.get("target") == "/models"]
            self.assertEqual(1, len(model_mounts), f"{worker_name} must mount /models")
            self.assertEqual(expected_vol, model_mounts[0].get("source"))
            self.assertTrue(model_mounts[0].get("read_only"), f"{worker_name} must mount /models read-only")

            env = svc.get("environment") or {}
            self.assertEqual("true", str(env.get("OC_MODEL_OFFLINE", "")).lower(), f"{worker_name} must serve offline")
            self.assertEqual("verify-existing-only", env.get("OC_MODEL_PROVISIONING"), f"{worker_name} must verify-only")

    def test_explicit_dotnet_trust_bindings_on_documentation_site(self) -> None:
        docs_env = self.default_config["services"]["documentation-site"].get("environment") or {}
        required_trust_keys = [
            "OpenConnect__Cloud__GatewayTrust__Enabled",
            "OpenConnect__Cloud__GatewayTrust__ClientCertificateSha256__0",
            "OpenConnect__Cloud__WorkerTrust__Enabled",
            "OpenConnect__Cloud__WorkerTrust__Certificates__0__DeploymentId",
            "OpenConnect__Cloud__WorkerTrust__Certificates__0__ClientCertificateSha256",
            "OpenConnect__Cloud__HostPrivacyTrust__Enabled",
            "OpenConnect__Cloud__HostPrivacyTrust__ClientCertificateSha256__0",
        ]
        for key in required_trust_keys:
            self.assertTrue(docs_env.get(key), f"documentation-site missing {key}")

        self.assertEqual("false", str(docs_env.get("CLOUD_GATEWAY_ENABLED", "")).lower())
        self.assertEqual("false", str(docs_env.get("DOCS_ASSISTANT_HOST_ENABLED", "")).lower())

    def test_hardening_healthchecks_and_document_isolation(self) -> None:
        for name, svc in self.default_config["services"].items():
            self.assertIn("ALL", svc.get("cap_drop") or [], f"{name} must drop ALL capabilities")
            self.assertIn(
                "no-new-privileges:true",
                svc.get("security_opt") or [],
                f"{name} must set no-new-privileges:true",
            )
            if name not in ROOT_INIT_SERVICES and name != "clamav":
                user = str(svc.get("user") or "")
                self.assertTrue(user and not user.startswith("0:"), f"{name} must run as non-root user")

            if name in LONGRUNNING_SERVICES:
                self.assertTrue(svc.get("healthcheck"), f"{name} must define a healthcheck")
                self.assertTrue(svc.get("mem_limit"), f"{name} must define mem_limit")
                self.assertTrue(svc.get("pids_limit"), f"{name} must define pids_limit")

        doc_worker = self.default_config["services"]["worker-document"]
        self.assertEqual("none", doc_worker.get("network_mode"), "worker-document must stay network_mode: none")
        self.assertTrue(doc_worker.get("read_only"), "worker-document must have read_only rootfs")

        doc_init = self.default_config["services"]["document-volume-init"]
        self.assertEqual("none", doc_init.get("network_mode"), "document-volume-init must stay network_mode: none")

        networks = self.default_config.get("networks") or {}
        self.assertTrue(networks.get("beta-private", {}).get("internal"), "beta-private must be internal: true")

    def test_empty_env_example_fails_closed_in_compose_config(self) -> None:
        clean_env = build_clean_subprocess_env()
        res = subprocess.run(
            [
                "docker",
                "compose",
                "--env-file",
                str(ENV_EXAMPLE_FILE),
                "-f",
                str(COMPOSE_FILE),
                "config",
                "--quiet",
            ],
            cwd=ROOT,
            env=clean_env,
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(0, res.returncode, "Empty .env.beta.example must fail closed during Compose validation")

    def test_linux_shell_scripts_use_lf_line_endings(self) -> None:
        shell_scripts = [
            ROOT / "scripts" / "beta" / "preflight.sh",
            ROOT / "scripts" / "beta" / "bootstrap.sh",
            ROOT / "infra" / "beta" / "nats-entrypoint.sh",
        ]
        for script in shell_scripts:
            self.assertTrue(script.is_file(), f"Missing script: {script}")
            raw = script.read_bytes()
            self.assertNotIn(b"\r\n", raw, f"Script {script} must use LF line endings (found CRLF)")

    def test_catalog_bootstrap_does_not_claim_unimplemented_work_succeeded(self) -> None:
        sh = shutil.which("sh") or shutil.which("bash")
        if not sh:
            self.skipTest("POSIX sh/bash not found on PATH")
        for mode in ("catalog", "all"):
            result = subprocess.run(
                [sh, "scripts/beta/bootstrap.sh", "--mode", mode],
                cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True,
            )
            self.assertNotEqual(0, result.returncode)
            self.assertIn("catalog initialization is not implemented", result.stderr)
            self.assertNotIn("verifying logical databases", result.stdout)

    def test_preflight_script_accepts_valid_and_rejects_invalid_without_leaking_secrets(self) -> None:
        sh = shutil.which("sh") or shutil.which("bash")
        if not sh:
            self.skipTest("POSIX sh/bash not found on PATH")

        def to_shell_path(p: Path) -> str:
            resolved = p.resolve()
            if os.name == "nt" and "system32" in sh.lower():
                drive = resolved.drive.rstrip(":").lower()
                rest = resolved.as_posix().split(":", 1)[1]
                return f"/mnt/{drive}{rest}"
            return resolved.as_posix()

        extra_flags = ["--skip-file-checks"] if (os.name == "nt" and "system32" in sh.lower()) else []
        preflight = "scripts/beta/preflight.sh"

        ok = subprocess.run(
            [sh, preflight, "--env-file", to_shell_path(self._env_file), *extra_flags],
            cwd=ROOT,
            capture_output=True,
            text=True,
        )
        self.assertEqual(0, ok.returncode, f"Valid env failed preflight:\n{ok.stdout}\n{ok.stderr}")
        self.assertNotIn(self._env_values["POSTGRES_PASSWORD"], ok.stdout + ok.stderr)

        # Reject placeholder secret, OC_TEST_MODE=true, local-fake, empty digest, and never print secret values.
        bad_env = dict(self._env_values)
        bad_env["POSTGRES_PASSWORD"] = "changeme-super-secret-value-999"
        bad_env["OC_TEST_MODE"] = "true"
        bad_env["OC_BETA_TRANSCRIPTION_BACKEND"] = "local-fake"
        bad_env["CLOUD_INFERENCE_MODEL_DIGEST"] = ""
        bad_env["OC_IMESSAGING_ENABLED"] = "false"
        bad_file = self._tmp_path / ".env.beta.bad"
        write_env_file(bad_file, bad_env)

        bad = subprocess.run(
            [sh, preflight, "--env-file", to_shell_path(bad_file), *extra_flags],
            cwd=ROOT,
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(0, bad.returncode, "Invalid env must fail preflight")
        combined = bad.stdout + bad.stderr
        self.assertNotIn("changeme-super-secret-value-999", combined, "Preflight must never print secret values")
        self.assertNotIn(self._env_values["OPENCONNECT_WORKER_TOKEN"], combined)
        self.assertIn("POSTGRES_PASSWORD", combined)
        self.assertIn("OC_TEST_MODE", combined)
        self.assertIn("OC_BETA_TRANSCRIPTION_BACKEND", combined)
        self.assertIn("CLOUD_INFERENCE_MODEL_DIGEST", combined)
        self.assertIn("OC_IMESSAGING_ENABLED", combined)

        for key, value, expected in (
            ("CLOUD_WORKER_TRUST_CERT_SHA256", "sha256:" + self._env_values["CLOUD_GATEWAY_TRUST_CERT_SHA256"], "distinct"),
            ("CLOUD_INFERENCE_MODEL_DIGEST", "sha256:" + "0" * 64, "all-zero"),
        ):
            invalid = dict(self._env_values)
            invalid[key] = value
            write_env_file(bad_file, invalid)
            result = subprocess.run(
                [sh, preflight, "--env-file", to_shell_path(bad_file), *extra_flags],
                cwd=ROOT, capture_output=True, text=True,
            )
            self.assertNotEqual(0, result.returncode, key)
            self.assertIn(expected, result.stderr)
            self.assertNotIn(self._env_values["POSTGRES_PASSWORD"], result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
