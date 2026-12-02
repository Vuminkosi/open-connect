"""Verification tests for the canonical Production Beta Compose topology (Task G1)."""

from __future__ import annotations

import hashlib
import ipaddress
import base64
import json
import os
from pathlib import Path
import re
import shutil
import socket
import ssl
import threading
import subprocess
import tempfile
import unittest
import uuid
from unittest.mock import MagicMock, patch
import xml.etree.ElementTree as ET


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
    "database-init",
    "cloud-migrate",
    "catalog-init",
    "application-migrate",
    "nats",
    "nats-volume-init",
    "broker-init",
    "outbox-dispatcher",
    "worker-inference",
    "worker-liveui",
    "worker-transcription",
    "worker-realtime-voice",
    "worker-kokoro",
    "worker-kokoro-cloud",
    "worker-security",
    "worker-imessaging",
    "minio",
    "minio-volume-init",
    "storage-init",
    "clamav",
    "clamav-database-init",
    "document-volume-init",
    "worker-document",
    "liveui-model-init",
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
    "worker-kokoro-cloud": "oc_beta_kokoro_models",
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
    "worker-kokoro-cloud",
    "worker-security",
    "worker-imessaging",
    "minio",
    "clamav",
    "worker-document",
    "telemetry",
}

ROOT_INIT_SERVICES = {"minio-volume-init", "document-volume-init", "nats-volume-init"}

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
        "docs-worker-tls",
        "app-worker-tls",
        "host-privacy",
        "app-key",
        "imessaging",
        "cloud-gateway",
        "inference-worker",
        "liveui-worker",
        "voice-worker",
        "transcription-source",
        "kokoro-source",
        "document-source",
        "clamav-source",
        "security-source",
    ):
        d = base_dir / name
        d.mkdir(parents=True, exist_ok=True)
        secret_dirs[name] = str(d)

    for filename in ("main.cvd", "daily.cvd"):
        (base_dir / "clamav-source" / filename).write_bytes(b"synthetic-signature-fixture")
    clamav_manifest = base_dir / "clamav-signatures.json"
    clamav_manifest.write_text(json.dumps({"files": {name: "sha256:" + hashlib.sha256(b"synthetic-signature-fixture").hexdigest()
                                                      for name in ("main.cvd", "daily.cvd")}}), encoding="utf-8")

    (base_dir / "app-key" / "certificate.pfx").write_bytes(b"fixture")
    (base_dir / "app-key" / "password").write_text("fixture-password", encoding="utf-8")
    (base_dir / "app-key" / "identity-signing-key").write_text("H7s2zP8cQ4vN9mW5bT6yR1kF3xL0jD8e", encoding="utf-8")
    (base_dir / "cloud-gateway" / "fingerprint-keys.json").write_text(
        "fp-key-2026-11:" + base64.b64encode(bytes(range(32))).decode("ascii") + "\n", encoding="ascii")
    for name in ("kokoro-worker-token", "transcription-worker-token"):
        (base_dir / "cloud-gateway" / name).write_text("W8r4kM2pN9vX6tQ3bL7zY5cJ", encoding="utf-8")

    for directory, filename, token in (
        ("inference-worker", "inference-worker-token", "inference-test-token-123"),
        ("liveui-worker", "liveui-worker-token", "liveui-test-token-456"),
    ):
        (base_dir / directory / "worker-token").write_text(token, encoding="utf-8")
        (base_dir / "cloud-gateway" / filename).write_text(token, encoding="utf-8")

    certificate_pins = {}
    if shutil.which("openssl"):
        for directory, filename, pin_key in (
            ("host-privacy", "client.crt", "CLOUD_HOST_PRIVACY_CERT_SHA256"),
            ("cloud-gateway", "gateway-client.crt", "CLOUD_GATEWAY_TRUST_CERT_SHA256"),
            ("inference-worker", "authority-client.crt", "CLOUD_INFERENCE_WORKER_CERT_SHA256"),
            ("liveui-worker", "authority-client.crt", "CLOUD_LIVEUI_WORKER_CERT_SHA256"),
            ("voice-worker", "authority-client.crt", "CLOUD_VOICE_WORKER_CERT_SHA256"),
        ):
            cert = base_dir / directory / filename
            subprocess.run(
                ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                 "-subj", f"/CN={directory}", "-keyout", str(cert.with_suffix(".key")), "-out", str(cert)],
                check=True, capture_output=True,
            )
            der = subprocess.run(["openssl", "x509", "-in", str(cert), "-outform", "DER"],
                                 check=True, capture_output=True).stdout
            certificate_pins[pin_key] = hashlib.sha256(der).hexdigest()
            if directory == "host-privacy":
                env = dict(os.environ, OC_TEST_PFX_PASSWORD="F5n9kM3pV7xQ2tR8bL4zY6cP")
                subprocess.run(
                    ["openssl", "pkcs12", "-export", "-in", str(cert), "-inkey", str(cert.with_suffix(".key")),
                     "-out", str(cert.with_suffix(".pfx")), "-passout", "env:OC_TEST_PFX_PASSWORD"],
                    check=True, capture_output=True, env=env,
                )

    if shutil.which("openssl"):
        edge_dir = base_dir / "edge-tls"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
             "-subj", "/CN=beta.openconnect.internal", "-addext", "subjectAltName=DNS:beta.openconnect.internal",
             "-keyout", str(edge_dir / "server.key"), "-out", str(edge_dir / "server.crt")],
            check=True, capture_output=True,
        )

    if shutil.which("openssl"):
        docs_dir = base_dir / "docs-tls"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
             "-subj", "/CN=documentation-site", "-addext", "subjectAltName=DNS:documentation-site",
             "-keyout", str(docs_dir / "server.key"), "-out", str(docs_dir / "server.crt")],
            check=True, capture_output=True,
        )
        pfx_env = dict(os.environ, OC_TEST_DOCS_PFX_PASSWORD="D7m2pK9vN4xQ8tR3bL6zY5cT")
        subprocess.run(
            ["openssl", "pkcs12", "-export", "-in", str(docs_dir / "server.crt"), "-inkey", str(docs_dir / "server.key"),
             "-out", str(docs_dir / "server.pfx"), "-passout", "env:OC_TEST_DOCS_PFX_PASSWORD"],
            check=True, capture_output=True, env=pfx_env,
        )
        for directory in ("cloud-gateway", "inference-worker", "liveui-worker", "voice-worker"):
            shutil.copyfile(docs_dir / "server.crt", base_dir / directory / "authority-ca.crt")

    if shutil.which("openssl"):
        worker_tls = base_dir / "worker-tls"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
             "-subj", "/CN=worker-tls", "-addext", "subjectAltName=DNS:worker-tls",
             "-keyout", str(worker_tls / "server.key"), "-out", str(worker_tls / "server.crt")],
            check=True, capture_output=True,
        )
        shutil.copyfile(worker_tls / "server.crt", worker_tls / "ca.crt")
        shutil.copyfile(worker_tls / "server.crt", base_dir / "cloud-gateway" / "worker-tls-ca.crt")
        shutil.copyfile(base_dir / "cloud-gateway" / "gateway-client.crt", worker_tls / "client-ca.crt")
        docs_worker = base_dir / "docs-worker-tls"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
             "-subj", "/CN=documentation-client", "-keyout", str(docs_worker / "client.key"),
             "-out", str(docs_worker / "client.crt")], check=True, capture_output=True,
        )
        with (worker_tls / "client-ca.crt").open("ab") as bundle:
            bundle.write((docs_worker / "client.crt").read_bytes())
        shutil.copyfile(worker_tls / "server.crt", docs_worker / "ca.crt")
        app_worker = base_dir / "app-worker-tls"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
             "-subj", "/CN=application-client", "-keyout", str(app_worker / "client.key"),
             "-out", str(app_worker / "client.crt")], check=True, capture_output=True,
        )
        with (worker_tls / "client-ca.crt").open("ab") as bundle:
            bundle.write((app_worker / "client.crt").read_bytes())
        shutil.copyfile(worker_tls / "server.crt", app_worker / "ca.crt")

    if shutil.which("openssl"):
        for directory, hostname, gateway_ca in (
            ("inference-worker", "worker-inference", "inference-ca.crt"),
            ("liveui-worker", "worker-liveui", "liveui-ca.crt"),
        ):
            worker_dir = base_dir / directory
            cert = worker_dir / "server.crt"
            key = worker_dir / "server.key"
            subprocess.run(
                ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                 "-subj", f"/CN={hostname}", "-addext", f"subjectAltName=DNS:{hostname}",
                 "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True,
            )
            for name in ("server-ca.crt", "gateway-client-ca.crt", "health-client.crt"):
                shutil.copyfile(cert, worker_dir / name)
            with (worker_dir / "gateway-client-ca.crt").open("ab") as bundle:
                bundle.write((base_dir / "cloud-gateway" / "gateway-client.crt").read_bytes())
            shutil.copyfile(key, worker_dir / "health-client.key")
            shutil.copyfile(cert, base_dir / "cloud-gateway" / gateway_ca)

    init_cfg = base_dir / "init.json"
    init_cfg.write_text("{}", encoding="utf-8")
    serve_cfg = base_dir / "serve.json"
    serve_cfg.write_text("{}", encoding="utf-8")

    values = {
        "OC_BETA_IMAGE_TAG": "beta-20261128",
        "OC_BETA_PUBLIC_HOST": "beta.openconnect.internal",
        "OC_BETA_PRIVATE_SUBNET": "172.30.41.0/24",
        "OC_BETA_PRIVATE_DYNAMIC_RANGE": "172.30.41.128/25",
        "OC_BETA_WAF_PRIVATE_IP": "172.30.41.10",
        "OC_BETA_REGION": "eu-west-1",
        "OC_BETA_OUTBOX_SUPERVISOR_TENANT": "01ARZ3NDEKTSV4RRFFQ69G5FAV",
        "OC_BETA_HTTP_PORT": "80",
        "OC_BETA_HTTPS_PORT": "443",
        "OC_BETA_PRIVACY_MODE": "strict-local",
        "OC_MODEL_DEVICE": "cpu",
        "OC_BETA_EDGE_TLS_DIR": secret_dirs["edge-tls"],
        "OC_BETA_DOCS_TLS_DIR": secret_dirs["docs-tls"],
        "OC_BETA_WORKER_TLS_DIR": secret_dirs["worker-tls"],
        "OC_BETA_DOCS_WORKER_TLS_DIR": secret_dirs["docs-worker-tls"],
        "OC_BETA_APP_WORKER_TLS_DIR": secret_dirs["app-worker-tls"],
        "OC_BETA_HOST_PRIVACY_SECRETS_DIR": secret_dirs["host-privacy"],
        "OC_BETA_APP_KEY_CERT_DIR": secret_dirs["app-key"],
        "OC_BETA_IMESSAGING_SECRETS_DIR": secret_dirs["imessaging"],
        "CLOUD_GATEWAY_SECRETS_DIR": secret_dirs["cloud-gateway"],
        "CLOUD_INFERENCE_WORKER_SECRETS_DIR": secret_dirs["inference-worker"],
        "CLOUD_LIVEUI_WORKER_SECRETS_DIR": secret_dirs["liveui-worker"],
        "CLOUD_VOICE_WORKER_SECRETS_DIR": secret_dirs["voice-worker"],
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
        "OPENCONNECT_WORKER_SIGNING_KEY": "S6t2nP9kM4vX8rQ3bL7zY5cW8dF2hJ6",
        "OPENCONNECT_SCAN_TOKEN": "C9v3mK7pN2xQ8tR4bL6zY5cM",
        "LIVEUI_WORKER_TOKEN": "L4p8kN2mV9xQ6tR3bW7zY5cK",
        "CLOUD_DOCS_TLS_CERTIFICATE_PASSWORD": "D7m2pK9vN4xQ8tR3bL6zY5cT",
        "CLOUD_HOST_PRIVACY_PFX_PASSWORD": "F5n9kM3pV7xQ2tR8bL4zY6cP",
        "CLOUD_FINGERPRINT_ACTIVE_KEY_ID": "fp-key-2026-11",
        "CLOUD_GATEWAY_TRUST_ENABLED": "true",
        "CLOUD_GATEWAY_TRUST_CERT_SHA256": certificate_pins.get("CLOUD_GATEWAY_TRUST_CERT_SHA256", "11" * 32),
        "CLOUD_WORKER_TRUST_ENABLED": "true",
        "CLOUD_INFERENCE_WORKER_CERT_SHA256": certificate_pins.get("CLOUD_INFERENCE_WORKER_CERT_SHA256", "22" * 32),
        "CLOUD_LIVEUI_WORKER_CERT_SHA256": certificate_pins.get("CLOUD_LIVEUI_WORKER_CERT_SHA256", "44" * 32),
        "CLOUD_VOICE_WORKER_CERT_SHA256": certificate_pins.get("CLOUD_VOICE_WORKER_CERT_SHA256", "55" * 32),
        "CLOUD_HOST_PRIVACY_TRUST_ENABLED": "true",
        "CLOUD_HOST_PRIVACY_CERT_SHA256": certificate_pins.get("CLOUD_HOST_PRIVACY_CERT_SHA256", "33" * 32),
        "CLOUD_OIDC_ENABLED": "true",
        "CLOUD_OIDC_AUTHORITY": "https://id.openconnect.internal",
        "CLOUD_OIDC_CLIENT_ID": "openconnect-beta-portal",
        "CLOUD_OIDC_CLIENT_SECRET": "O3v7mK9pN4xQ2tR8bL6zY5cG",
        "OPENCONNECT_REASONING_ENDPOINT": "https://api.reasoning.internal/v1",
        "OPENCONNECT_REASONING_MODEL": "reasoning-tool-model-v1",
        "CLOUD_INFERENCE_EXECUTION_ENABLED": "true",
        "CLOUD_INFERENCE_TOKENIZER_ENABLED": "true",
        "CLOUD_INFERENCE_DEPLOYMENT_ID": "11111111-1111-1111-1111-111111111111",
        "CLOUD_INFERENCE_MODEL_ID": "org/inference-gguf",
        "CLOUD_INFERENCE_PROVIDER": "local-gguf",
        "CLOUD_INFERENCE_MODEL_REVISION": "rev-inf-001",
        "CLOUD_INFERENCE_MODEL_DIGEST": "sha256:" + "44" * 32,
        "CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED": "true",
        "CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED": "true",
        "OC_BETA_INFERENCE_SOURCE_FILE": str(init_cfg),
        "OC_BETA_LIVEUI_SOURCE_FILE": str(init_cfg),
        "OC_BETA_META_CONTRACT_FILE": str(init_cfg),
        "OC_BETA_META_API_KEY_FILE": str(init_cfg),
        "OC_BETA_META_PROXY_TOKEN_FILE": str(init_cfg),
        "CLOUD_INFERENCE_MODEL_FORMAT": "chatml",
        "CLOUD_INFERENCE_MODEL_PATH": "/models/inference.gguf",
        "CLOUD_LIVEUI_EXECUTION_ENABLED": "true",
        "CLOUD_LIVEUI_METERED_ENABLED": "true",
        "CLOUD_LIVEUI_DEPLOYMENT_ID": "22222222-2222-2222-2222-222222222222",
        "CLOUD_LIVEUI_MODEL_ID": "bartowski/Qwen_Qwen3-0.6B-GGUF",
        "CLOUD_LIVEUI_MODEL_REVISION": "60b85c0e3d8fe0f6474f406922a26d12aca4550d",
        "CLOUD_LIVEUI_MODEL_FILENAME": "Qwen_Qwen3-0.6B-Q4_K_M.gguf",
        "CLOUD_LIVEUI_MODEL_SHA256": "9acfc1e001311f34b4252001b626f2e466d592a42065f66571bff3790d4e1b14",
        "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED": "true",
        "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED": "true",
        "OC_BETA_TRANSCRIPTION_BACKEND": "local-model",
        "OC_TRANSCRIPTION_MODEL": "example/whisper",
        "OC_TRANSCRIPTION_MODEL_FINGERPRINT": "ab" * 32,
        "TRANSCRIPTION_MAX_AUDIO_BYTES": "5760044",
        "TRANSCRIPTION_MAX_DURATION_MS": "120000",
        "OC_TRANSCRIPTION_MODEL_REVISION": "a" * 40,
        "OC_TRANSCRIPTION_MODEL_DIGEST": "55" * 32,
        "OC_BETA_TRANSCRIPTION_SOURCE_DIR": secret_dirs["transcription-source"],
        "OC_BETA_TRANSCRIPTION_MANIFEST_FILE": str(init_cfg),
        "CLOUD_VOICE_EXECUTION_ENABLED": "true",
        "CLOUD_VOICE_DEPLOYMENT_ID": "33333333-3333-3333-3333-333333333333",
        "OC_KOKORO_CLOUD_CONSUMPTION_ENABLED": "true",
        "OC_KOKORO_MODEL": "hexgrad/Kokoro-82M",
        "OC_KOKORO_MODEL_REVISION": "rev-kokoro-001",
        "OC_KOKORO_MODEL_DIGEST": "sha256:496dba118d1a58f5f3db2efc88dbdc216e0483fc89fe6e47ee1f2c53f18ad1e4",
        "OC_BETA_KOKORO_SOURCE_DIR": secret_dirs["kokoro-source"],
        "OC_SECURITY_RULES_ENABLED": "true",
        "OC_SECURITY_MALWARE_ENABLED": "true",
        "OC_SECURITY_MODEL_REVISION": "rev-sec-001",
        "OC_SECURITY_MODEL_DIGEST": "77" * 32,
        "OC_BETA_SECURITY_SOURCE_DIR": secret_dirs["security-source"],
        "OC_IMESSAGING_ENABLED": "true",
        "OC_DOCUMENT_ENABLED": "true",
        "OC_DOCUMENT_ANALYZE_ENABLED": "true",
        "OC_DOCUMENT_MODEL_REVISION": "rev-doc-001",
        "OC_DOCUMENT_MODEL_DIGEST": "88" * 32,
        "OC_BETA_DOCUMENT_SOURCE_DIR": secret_dirs["document-source"],
        "OC_BETA_DOCUMENT_SERVE_CONFIG": str(serve_cfg),
        "OC_BETA_CLAMAV_SOURCE_DIR": secret_dirs["clamav-source"],
        "OC_BETA_CLAMAV_MANIFEST_FILE": str(clamav_manifest),
    }
    catalog = base_dir / "catalog.json"
    definitions = (
        ("inference.chat", "CLOUD_INFERENCE", "beta-inference-primary", values["CLOUD_INFERENCE_MODEL_ID"],
         values["CLOUD_INFERENCE_MODEL_REVISION"], values["CLOUD_INFERENCE_MODEL_DIGEST"]),
        ("inference.liveui", "CLOUD_LIVEUI", "beta-liveui-primary", values["CLOUD_LIVEUI_MODEL_ID"],
         values["CLOUD_LIVEUI_MODEL_REVISION"], "sha256:" + values["CLOUD_LIVEUI_MODEL_SHA256"]),
        ("voice.synthesize", "CLOUD_VOICE", "beta-voice-primary", values["OC_KOKORO_MODEL"],
         values["OC_KOKORO_MODEL_REVISION"], values["OC_KOKORO_MODEL_DIGEST"]),
    )
    catalog.write_text(json.dumps([
        {"id": values[prefix + "_DEPLOYMENT_ID"], "capabilityId": capability, "endpointReference": endpoint,
         "transport": "https-mtls", "region": values["OC_BETA_REGION"], "contractVersion": "v1", "modelId": model,
         "modelRevision": revision, "modelDigest": digest, "imageDigest": "sha256:" + "d" * 64,
         "concurrencyLimit": 1, "enabled": True}
        for capability, prefix, endpoint, model, revision, digest in definitions
    ]), encoding="utf-8")
    values["OC_BETA_CATALOG_MANIFEST_FILE"] = str(catalog)
    return values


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
    def test_application_gateway_waits_for_cloud_gateway(self) -> None:
        for filename in ("docker-compose-beta.yml", "docker-compose-beta-prod.yml"):
            with self.subTest(compose=filename):
                result = subprocess.run(
                    ["docker", "compose", "--env-file", str(self._env_file), "-f",
                     str(ROOT / filename), "config", "--format", "json"],
                    cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
                )
                services = json.loads(result.stdout)["services"]
                self.assertEqual("service_healthy", services["application-gateway"]["depends_on"]["cloud-gateway"]["condition"])
                self.assertNotIn("application-gateway", services["cloud-gateway"]["depends_on"])

    def test_beta_grant_authority_shares_only_required_identity_files(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        docs, app = services["documentation-site"], services["application-gateway"]
        self.assertEqual("/run/openconnect-app-identity/identity-signing-key", docs["environment"]["OpenConnect__Cloud__ApplicationGrantKeyFile"])
        self.assertEqual("/run/openconnect-authority/authority-ca.crt", app["environment"]["OpenConnect__Cloud__AuthorityServerCaPath"])
        self.assertEqual("https://worker-tls:8447", app["environment"]["OpenConnect__Cloud__GatewayOrigin"])
        for service, target in ((docs, "/run/openconnect-app-identity/identity-signing-key"),
                                (app, "/run/openconnect-authority/authority-ca.crt")):
            mount = next(item for item in service["volumes"] if item["target"] == target)
            self.assertEqual("bind", mount["type"])
            self.assertTrue(mount["read_only"])
            self.assertFalse(mount.get("bind", {}).get("create_host_path", False))

    def test_production_application_identity_uses_persistent_secret_volume(self) -> None:
        values = dict(self._env_values)
        values.pop("OC_BETA_APP_KEY_CERT_DIR", None)
        env_file = self._tmp_path / "generated-app-identity.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        initializer = services["app-identity-init"]
        self.assertEqual("none", initializer["network_mode"])
        legacy = next(m for m in initializer["volumes"] if m["target"] == "/legacy/app")
        self.assertEqual("bind", legacy["type"])
        self.assertTrue(legacy["read_only"])
        self.assertFalse(legacy.get("bind", {}).get("create_host_path", False))
        application = services["application-gateway"]
        self.assertEqual("service_completed_successfully", application["depends_on"]["app-identity-init"]["condition"])
        self.assertEqual("/run/openconnect-app-identity/identity-signing-key",
                         application["environment"]["OpenConnect__Assistant__Identity__SigningKeyFile"])
        self.assertTrue(next(m for m in application["volumes"] if m["target"] == "/run/openconnect-app-identity")["read_only"])
        self.assertNotIn("OpenConnect__Assistant__Model__ApiKeyFile", application["environment"])
        self.assertNotIn("OPENCONNECT_META_PROXY_TOKEN_FILE", application["environment"])
        self.assertEqual({"beta-private"}, set(application["networks"]))
        self.assertFalse(any(m["target"] in {"/run/openconnect-meta-api", "/run/openconnect-meta-token"} for m in application["volumes"]))

    def test_production_cloud_secrets_use_generated_volumes_and_optional_imports(self) -> None:
        values = dict(self._env_values)
        for key in ("CLOUD_GATEWAY_SECRETS_DIR", "CLOUD_INFERENCE_WORKER_SECRETS_DIR",
                    "CLOUD_LIVEUI_WORKER_SECRETS_DIR", "CLOUD_FINGERPRINT_ACTIVE_KEY_ID"):
            values.pop(key, None)
        env_file = self._tmp_path / "generated-cloud-secrets.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        initializer = services["cloud-secrets-init"]
        self.assertEqual("none", initializer["network_mode"])
        self.assertEqual("v1", initializer["environment"]["CLOUD_FINGERPRINT_ACTIVE_KEY_ID"])
        for target in ("/legacy/cloud", "/legacy/inference", "/legacy/liveui"):
            mount = next(m for m in initializer["volumes"] if m["target"] == target)
            self.assertEqual("bind", mount["type"])
            self.assertTrue(mount["read_only"])
            self.assertFalse(mount.get("bind", {}).get("create_host_path", False))
        for name in ("cloud-gateway", "worker-inference", "worker-liveui"):
            service = services[name]
            self.assertEqual("service_completed_successfully", service["depends_on"]["cloud-secrets-init"]["condition"])
            mount = next(m for m in service["volumes"] if m["target"] == "/run/openconnect-cloud")
            self.assertEqual("volume", mount["type"])
            self.assertTrue(mount["read_only"])
        self.assertEqual("v1", services["cloud-gateway"]["environment"]["CLOUD_FINGERPRINT_ACTIVE_KEY_ID"])

    def test_production_worker_auth_uses_separate_generated_files(self) -> None:
        values = dict(self._env_values)
        for key in ("OPENCONNECT_WORKER_TOKEN", "OPENCONNECT_SCAN_TOKEN", "OPENCONNECT_WORKER_SIGNING_KEY"):
            values.pop(key, None)
        env_file = self._tmp_path / "generated-worker-secrets.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        self.assertEqual("none", services["worker-secrets-init"]["network_mode"])
        workers = ("worker-transcription", "worker-realtime-voice", "worker-kokoro", "worker-kokoro-cloud",
                   "worker-security", "worker-imessaging", "worker-document")
        for name in workers:
            service = services[name]
            self.assertEqual("service_completed_successfully", service["depends_on"]["worker-secrets-init"]["condition"])
            self.assertIn("/bootstrap-assets/current/scripts/worker_secrets_exec.py", service["entrypoint"])
            for key in ("OPENCONNECT_WORKER_TOKEN", "OPENCONNECT_SCAN_TOKEN", "OPENCONNECT_WORKER_SIGNING_KEY"):
                self.assertNotIn(key, service["environment"], name)
        security = services["worker-security"]
        self.assertEqual("/run/openconnect-scan-token/value", security["environment"]["OPENCONNECT_SCAN_TOKEN_FILE"])
        self.assertFalse(any(m["target"] == "/run/openconnect-worker-token" for m in security["volumes"]))
        app = services["application-gateway"]
        for target in ("/run/openconnect-worker-token", "/run/openconnect-scan-token", "/run/openconnect-signing-key"):
            self.assertTrue(next(m for m in app["volumes"] if m["target"] == target)["read_only"])

    def test_production_minio_root_uses_persistent_file_credentials(self) -> None:
        values = dict(self._env_values)
        values.pop("OC_MINIO_ROOT_USER", None)
        values.pop("OC_MINIO_ROOT_PASSWORD", None)
        values.pop("OC_STORAGE_BOOTSTRAP_ACCESS_KEY", None)
        values.pop("OC_STORAGE_BOOTSTRAP_SECRET_KEY", None)
        env_file = self._tmp_path / "generated-minio.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        initializer = services["minio-root-credential-init"]
        self.assertEqual("none", initializer["network_mode"])
        self.assertEqual("service_completed_successfully", services["minio"]["depends_on"]["minio-root-credential-init"]["condition"])
        server = services["minio"]
        self.assertNotIn("MINIO_ROOT_USER", server["environment"])
        self.assertNotIn("MINIO_ROOT_PASSWORD", server["environment"])
        self.assertEqual("/run/openconnect-minio-root/access-key", server["environment"]["MINIO_ROOT_USER_FILE"])
        self.assertEqual("/run/openconnect-minio-root/secret-key", server["environment"]["MINIO_ROOT_PASSWORD_FILE"])
        mount = next(m for m in server["volumes"] if m["target"] == "/run/openconnect-minio-root")
        self.assertTrue(mount["read_only"])
        for name in ("application-gateway", "worker-document"):
            self.assertFalse(any(m["target"] == "/run/openconnect-minio-root" for m in services[name].get("volumes", [])))
        storage = services["storage-init"]
        self.assertEqual("service_completed_successfully", storage["depends_on"]["minio-app-credential-init"]["condition"])
        for target in ("/run/openconnect-minio-root", "/run/openconnect-minio-app"):
            self.assertTrue(next(m for m in storage["volumes"] if m["target"] == target)["read_only"])
        application = services["application-gateway"]
        self.assertNotIn("OpenConnect__Storage__Minio__SecretKey", application["environment"])
        self.assertTrue(next(m for m in application["volumes"] if m["target"] == "/run/openconnect-minio-app")["read_only"])

    def test_production_nats_uses_separate_persistent_credentials(self) -> None:
        values = dict(self._env_values)
        for key in ("NATS_APP_USER", "NATS_BOOTSTRAP_USER", "NATS_APP_PASSWORD", "NATS_BOOTSTRAP_PASSWORD"):
            values.pop(key, None)
        env_file = self._tmp_path / "generated-nats.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        initializer = services["nats-credential-init"]
        self.assertEqual("none", initializer["network_mode"])
        self.assertEqual("service_completed_successfully", services["nats"]["depends_on"]["nats-credential-init"]["condition"])
        for name, target in (("nats", "/run/openconnect-nats-app"), ("nats", "/run/openconnect-nats-admin"),
                             ("broker-init", "/run/openconnect-nats-admin"), ("application-gateway", "/run/openconnect-nats-app"),
                             ("outbox-dispatcher", "/run/openconnect-nats-app"), ("worker-imessaging", "/run/openconnect-nats-app")):
            service = services[name]
            mount = next(m for m in service["volumes"] if m["target"] == target)
            self.assertTrue(mount["read_only"], name)
            self.assertNotIn("NATS_APP_PASSWORD", service["environment"], name)
            self.assertNotIn("NATS_BOOTSTRAP_PASSWORD", service["environment"], name)
        for name in ("application-gateway", "outbox-dispatcher", "worker-imessaging"):
            self.assertFalse(any(m["target"] == "/run/openconnect-nats-admin" for m in services[name]["volumes"]))

    def test_production_database_uses_persistent_file_credentials(self) -> None:
        values = dict(self._env_values)
        values.pop("POSTGRES_PASSWORD", None)
        env_file = self._tmp_path / "generated-postgres.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        self.assertEqual("none", services["postgres-credential-init"]["network_mode"])
        self.assertEqual("service_completed_successfully", services["postgres"]["depends_on"]["postgres-credential-init"]["condition"])
        for name in ("postgres", "database-init", "cloud-migrate", "catalog-init", "application-migrate",
                     "documentation-site", "application-gateway", "outbox-dispatcher"):
            service = services[name]
            mount = next(m for m in service["volumes"] if m["target"] == "/run/openconnect-postgres")
            self.assertTrue(mount["read_only"], name)
            self.assertIn("10001", service["group_add"], name)
            self.assertNotIn("POSTGRES_PASSWORD", service["environment"], name)
            key = "POSTGRES_PASSWORD_FILE" if name in ("postgres", "database-init") else "OPENCONNECT_POSTGRES_PASSWORD_FILE"
            self.assertEqual("/run/openconnect-postgres/password", service["environment"][key])
            self.assertNotIn("Password=", " ".join(str(value) for value in service["environment"].values()))

    def test_production_uses_pinned_model_metadata_without_operator_values(self) -> None:
        values = dict(self._env_values)
        for key in ("CLOUD_LIVEUI_MODEL_ID", "CLOUD_LIVEUI_MODEL_REVISION", "CLOUD_LIVEUI_MODEL_FILENAME",
                    "CLOUD_LIVEUI_MODEL_SHA256", "OC_KOKORO_MODEL_REVISION", "OC_KOKORO_MODEL_DIGEST"):
            values.pop(key, None)
        env_file = self._tmp_path / "model-defaults.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f", str(ROOT / "docker-compose-beta-prod.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        liveui = services["worker-liveui"]["environment"]
        self.assertEqual("bartowski/Qwen_Qwen3-0.6B-GGUF", liveui["MODEL_ID"])
        self.assertEqual("60b85c0e3d8fe0f6474f406922a26d12aca4550d", liveui["MODEL_REVISION"])
        self.assertEqual("9acfc1e001311f34b4252001b626f2e466d592a42065f66571bff3790d4e1b14", liveui["MODEL_SHA256"])
        catalog = services["catalog-manifest-init"]["environment"]
        self.assertEqual(liveui["MODEL_ID"], catalog["CLOUD_LIVEUI_MODEL_ID"])
        self.assertEqual(liveui["MODEL_REVISION"], catalog["CLOUD_LIVEUI_MODEL_REVISION"])
        self.assertEqual(liveui["MODEL_SHA256"], catalog["CLOUD_LIVEUI_MODEL_SHA256"])
        self.assertEqual("f3ff3571791e39611d31c381e3a41a3af07b4987", catalog["OC_KOKORO_MODEL_REVISION"])
        self.assertEqual("sha256:496dba118d1a58f5f3db2efc88dbdc216e0483fc89fe6e47ee1f2c53f18ad1e4",
                         catalog["OC_KOKORO_MODEL_DIGEST"])

    def test_disabled_security_models_need_no_host_asset_mount(self) -> None:
        for filename in ("docker-compose-beta.yml", "docker-compose-beta-prod.yml"):
            result = subprocess.run(
                ["docker", "compose", "--env-file", str(self._env_file), "-f", str(ROOT / filename), "config", "--format", "json"],
                cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
            )
            services = json.loads(result.stdout)["services"]
            for name in ("security-model-init", "worker-security"):
                self.assertFalse(any(mount["target"] == "/input/security" for mount in services[name].get("volumes", [])))

            result = subprocess.run(
                ["docker", "compose", "--env-file", str(self._env_file), "-f", str(ROOT / filename), "-f",
                 str(ROOT / "docker-compose-beta-operator-import.yml"), "config", "--format", "json"],
                cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
            )
            services = json.loads(result.stdout)["services"]
            for name in ("security-model-init", "worker-security"):
                mount = next(m for m in services[name]["volumes"] if m["target"] == "/input/security")
                self.assertEqual("bind", mount["type"])
                self.assertTrue(mount["read_only"])
                self.assertFalse(mount.get("bind", {}).get("create_host_path", False))

    def test_production_meta_defaults_use_release_verified_contract(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        path = "/bootstrap-assets/current/infra/meta-provider-contract.json"
        for name in ("catalog-init", "cloud-gateway", "worker-inference"):
            service = services[name]
            self.assertEqual(path, service["environment"]["OPENCONNECT_META_RELEASE_CONTRACT_FILE"])
            self.assertIn("/app/bootstrap/meta_defaults.py", service["entrypoint"])
            mount = next(m for m in service["volumes"] if m["target"] == "/bootstrap-assets")
            self.assertTrue(mount["read_only"])
            self.assertEqual("service_completed_successfully", service["depends_on"]["bootstrap-assets-init"]["condition"])
        self.assertEqual(path, services["cloud-gateway"]["environment"]["CLOUD_INFERENCE_META_CONTRACT_FILE"])
        self.assertEqual(path, services["worker-inference"]["environment"]["OPENCONNECT_CLOUD_META_CONTRACT_FILE"])

    def test_release_renderer_produces_valid_digest_pinned_compose(self) -> None:
        import importlib.util

        spec = importlib.util.spec_from_file_location("render_release_bundle", ROOT / "scripts/beta/render_release_bundle.py")
        renderer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(renderer)
        source = (ROOT / "docker-compose-beta-prod.yml").read_text(encoding="utf-8")
        names = {match.group(2) for match in renderer.IMAGE.finditer(source)}
        revision = "a" * 40
        records = [{"name": name, "digest": "sha256:" + hashlib.sha256(name.encode()).hexdigest(),
                    "revision": revision, "version": "1.2.9"} for name in names]
        rendered, metadata = renderer.render(source, records, revision)
        compose_file = self._tmp_path / "pinned-release.yml"
        compose_file.write_text(rendered, encoding="utf-8")
        result = subprocess.run(["docker", "compose", "--env-file", str(self._env_file), "-f", str(compose_file),
                                 "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
                                capture_output=True, text=True, check=True)
        services = json.loads(result.stdout)["services"]
        for name, service in services.items():
            image = service.get("image", "")
            if "vuminkosimatibe/openconnect-" in image:
                self.assertRegex(image, r"^docker\.io/vuminkosimatibe/openconnect-[a-z0-9-]+:1\.2\.9@sha256:[0-9a-f]{64}$", name)
        self.assertEqual(names, set(metadata["images"]))
        initializer = services["catalog-manifest-init"]
        self.assertEqual("none", initializer["network_mode"])
        for variable, image in renderer.CATALOG_DIGESTS.items():
            key = variable[2:-3]
            self.assertEqual(metadata["images"][image], initializer["environment"][key])
        catalog = services["catalog-init"]
        self.assertEqual("service_completed_successfully", catalog["depends_on"]["catalog-manifest-init"]["condition"])
        self.assertEqual("/run/openconnect-catalog/catalog.json", catalog["environment"]["OC_BETA_CATALOG_MANIFEST_PATH"])
        mount = next(m for m in catalog["volumes"] if m["target"] == "/run/openconnect-catalog")
        self.assertTrue(mount["read_only"])

    def test_production_pki_is_scoped_to_each_service(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        init = services["pki-init"]
        self.assertEqual("none", init["network_mode"])
        self.assertEqual("service_completed_successfully", init["depends_on"]["meta-token-init"]["condition"])
        targets = {mount["target"] for mount in init["volumes"]}
        self.assertIn("/bootstrap-pki", targets)
        roles = {"cloud-gateway", "inference", "liveui", "voice", "worker-tls", "worker-server-trust", "docs-worker",
                 "app-worker", "docs-server", "host-privacy", "app-data-protection", "deployment-bindings"}
        self.assertTrue({"/exports/" + role for role in roles} <= targets)
        for name in ("cloud-gateway", "worker-inference", "worker-liveui", "worker-kokoro-cloud",
                     "worker-tls", "storage-init", "documentation-site", "application-gateway"):
            service = services[name]
            self.assertEqual("service_completed_successfully", service["depends_on"]["pki-init"]["condition"])
            self.assertFalse(any(mount["target"] == "/bootstrap-pki" for mount in service.get("volumes", [])))
            pki_volumes = [mount for mount in service["volumes"] if "pki_" in mount["source"]]
            self.assertTrue(pki_volumes, name)
            self.assertTrue(all(mount["read_only"] for mount in pki_volumes), name)
        cloud = services["cloud-gateway"]["environment"]
        self.assertNotEqual(cloud["CLOUD_INFERENCE_CERT_FILE"], cloud["CLOUD_LIVEUI_CERT_FILE"])
        self.assertNotEqual(cloud["CLOUD_INFERENCE_CERT_FILE"], cloud["CLOUD_AUTHORITY_CERT_FILE"])
        for name in ("worker-inference", "worker-liveui", "worker-kokoro-cloud"):
            env = services[name]["environment"]
            self.assertEqual("/run/openconnect-pki/current/authority-ca.crt", env["OPENCONNECT_CLOUD_AUTHORITY_CA_FILE"])
            self.assertEqual("/run/openconnect-pki/current/authority-client.crt", env["OPENCONNECT_CLOUD_WORKER_CERT_FILE"])
            self.assertEqual("/run/openconnect-pki/current/authority-client.key", env["OPENCONNECT_CLOUD_WORKER_KEY_FILE"])
        storage = services["storage-init"]
        trust = next(mount for mount in storage["volumes"] if mount["target"] == "/run/worker-tls")
        self.assertTrue(trust["source"].endswith("oc_beta_pki_worker_trust"))
        self.assertEqual("/run/openconnect-pki-docs/current/settings.json",
                         services["documentation-site"]["environment"]["OPENCONNECT_GENERATED_CONFIG"])
        self.assertEqual("/run/openconnect-pki-app/current/settings.json",
                         services["application-gateway"]["environment"]["OPENCONNECT_GENERATED_CONFIG"])
        for name in ("cloud-gateway", "worker-kokoro-cloud", "catalog-init"):
            service = services[name]
            mount = next(m for m in service["volumes"] if m["target"] == "/run/openconnect-bindings")
            self.assertTrue(mount["read_only"], name)
        self.assertEqual("/run/openconnect-bindings/current/settings.json",
                         services["cloud-gateway"]["environment"]["OPENCONNECT_DEPLOYMENT_BINDINGS_FILE"])
        self.assertEqual("/run/openconnect-bindings/current/settings.json",
                         services["worker-kokoro-cloud"]["environment"]["OPENCONNECT_DEPLOYMENT_BINDINGS_FILE"])
        self.assertEqual("/run/openconnect-bindings/current/settings.json",
                         services["catalog-init"]["environment"]["OPENCONNECT_GENERATED_CONFIG"])

    def test_production_meta_key_is_delivered_only_to_provider_workers(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        init = services["meta-key-init"]
        self.assertEqual("none", init["network_mode"])
        source = next(m for m in init["volumes"] if m["target"] == "/input/api-key")
        self.assertEqual("bind", source["type"])
        self.assertTrue(source["read_only"])
        self.assertFalse(source.get("bind", {}).get("create_host_path", False))
        for name in ("worker-inference", "worker-transcription"):
            service = services[name]
            self.assertEqual("service_completed_successfully", service["depends_on"]["meta-key-init"]["condition"])
            mount = next(m for m in service["volumes"] if m["target"] == "/run/openconnect-meta-api")
            self.assertEqual("volume", mount["type"])
            self.assertTrue(mount["read_only"])
        self.assertFalse(any(m["target"] == "/run/openconnect-meta-api"
                             for m in services["meta-egress"].get("volumes", [])))

    def test_production_waf_is_published_with_rules_and_no_host_configuration(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        waf = json.loads(result.stdout)["services"]["waf"]
        self.assertEqual("vuminkosimatibe/openconnect-waf:latest", waf["image"])
        self.assertEqual("On", waf["environment"]["MODSEC_RULE_ENGINE"])
        self.assertFalse(any(mount["type"] == "bind" for mount in waf.get("volumes", [])))
        dockerfile = (ROOT / "infra/beta/Dockerfile.waf").read_text(encoding="utf-8")
        self.assertIn("owasp/modsecurity-crs:", dockerfile)
        self.assertIn("infra/beta/waf-crs-exclusions.conf", dockerfile)
        self.assertIn("infra/beta/waf.conf", dockerfile)
        workflow = (ROOT / ".github/workflows/docker_release.yml").read_text(encoding="utf-8")
        self.assertIn("name: openconnect-waf, context: '.', dockerfile: infra/beta/Dockerfile.waf", workflow)

    def test_production_edge_and_worker_tls_use_packaged_configuration(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        for configuration in (self.default_config["services"], services):
            self.assertEqual("true", str(configuration["documentation-site"]["environment"]["OpenConnect__Assistant__EnableContinuousVoice"]).lower())
        waf = (ROOT / "infra/beta/waf.conf").read_text(encoding="utf-8")
        voice_route = waf.split("location ^~ /openconnect/v1/voice/realtime/", 1)[1].split("location @documentation_voice_bridge", 1)[0]
        bridge_route = waf.split("location @documentation_voice_bridge", 1)[1].split("# Application Gateway", 1)[0]
        self.assertIn("oc-ticket", voice_route)
        self.assertIn("proxy_pass http://application-gateway:8098", voice_route)
        self.assertIn("proxy_pass http://documentation-site:8080", bridge_route)
        edge, proxy = services["edge"], services["worker-tls"]
        self.assertEqual("https://worker-tls:8447", services["application-gateway"]["environment"]["OpenConnect__Cloud__GatewayOrigin"])
        self.assertNotIn("application-gateway", services["cloud-gateway"]["depends_on"])
        self.assertEqual("/bootstrap-assets/current/infra/edge-production.conf", edge["environment"]["OC_BETA_EDGE_CONFIG"])
        self.assertIn("/bootstrap-assets/current/scripts/edge-acme-entrypoint.sh", edge["entrypoint"])
        self.assertIn("/bootstrap-assets/current/infra/worker-tls-production.conf", proxy["command"])
        standard = (ROOT / "infra/beta/worker-tls.conf").read_text(encoding="utf-8")
        production = (ROOT / "infra/beta/worker-tls-production.conf").read_text(encoding="utf-8")
        self.assertEqual(standard, production.replace("/run/worker-tls/current/", "/run/worker-tls/"))
        self.assertIn("ssl_verify_client on;", production)
        cloud_listener = production.split("listen 8447 ssl;", 1)[1].split("# MinIO object storage", 1)[0]
        self.assertIn("ssl_verify_client on;", cloud_listener)
        self.assertIn("resolver 127.0.0.11", cloud_listener)
        self.assertIn("location = /cloud/v1/inference/chat", cloud_listener)
        self.assertIn("limit_except POST { deny all; }", cloud_listener)
        self.assertIn("location = /cloud/v1/health/ready", cloud_listener)
        self.assertIn("limit_except GET { deny all; }", cloud_listener)
        self.assertIn("location / { return 404; }", cloud_listener)
        for name, service in (("edge", edge), ("worker-tls", proxy)):
            self.assertEqual("service_completed_successfully", service["depends_on"]["bootstrap-assets-init"]["condition"])
            mount = next(m for m in service["volumes"] if m["target"] == "/bootstrap-assets")
            self.assertTrue(mount["read_only"], name)

    def test_production_broker_initializer_has_accessible_working_directory(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        broker = json.loads(result.stdout)["services"]["broker-init"]
        self.assertEqual("65532:65532", broker["user"])
        self.assertTrue(broker["read_only"])
        self.assertEqual("/tmp", broker["working_dir"])
        self.assertTrue(any(value.startswith("/tmp:") for value in broker["tmpfs"]))

    def test_production_google_identity_can_reuse_oidc_credentials(self) -> None:
        values = dict(self._env_values)
        values["CLOUD_OIDC_GOOGLE_ENABLED"] = "true"
        values.pop("CLOUD_OIDC_GOOGLE_CLIENT_ID", None)
        values.pop("CLOUD_OIDC_GOOGLE_CLIENT_SECRET", None)
        env_file = self._tmp_path / "google-identity.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        identity = json.loads(result.stdout)["services"]["documentation-site"]["environment"]
        self.assertEqual("true", identity["OpenConnect__Cloud__Identity__Google__Enabled"])
        self.assertEqual(values["CLOUD_OIDC_CLIENT_ID"], identity["OpenConnect__Cloud__Identity__Google__ClientId"])
        self.assertEqual(values["CLOUD_OIDC_CLIENT_SECRET"], identity["OpenConnect__Cloud__Identity__Google__ClientSecret"])

    def test_production_meta_relay_has_dedicated_dual_stack_egress(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        config = json.loads(result.stdout)
        relay = config["services"]["meta-egress"]
        self.assertEqual({"beta-meta-private", "beta-meta-egress"}, set(relay["networks"]))
        self.assertTrue(config["networks"]["beta-meta-egress"]["enable_ipv6"])
        self.assertNotIn("ports", relay)
        self.assertNotIn("beta-meta-egress", config["services"]["worker-inference"]["networks"])

    def test_production_nats_uses_packaged_configuration(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        nats = json.loads(result.stdout)["services"]["nats"]
        self.assertEqual("/bootstrap-assets/current/infra/nats.conf", nats["environment"]["NATS_TEMPLATE_PATH"])
        self.assertIn("/bootstrap-assets/current/infra/nats-entrypoint.sh", nats["entrypoint"])
        self.assertEqual("service_completed_successfully", nats["depends_on"]["bootstrap-assets-init"]["condition"])
        mount = next(m for m in nats["volumes"] if m["target"] == "/bootstrap-assets")
        self.assertTrue(mount["read_only"])

    def test_production_bootstrap_assets_supply_telemetry_and_initializers(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        self.assertEqual("none", services["bootstrap-assets-init"]["network_mode"])
        for name in ("telemetry", "database-init", "broker-init"):
            service = services[name]
            self.assertEqual("service_completed_successfully", service["depends_on"]["bootstrap-assets-init"]["condition"])
            mounts = [mount for mount in service["volumes"] if mount["target"] == "/bootstrap-assets"]
            self.assertEqual(1, len(mounts), name)
            self.assertTrue(mounts[0]["read_only"])
        self.assertIn("--config=/bootstrap-assets/current/infra/otel-collector.yaml", services["telemetry"]["command"])
        for name in ("database-init", "broker-init"):
            self.assertIn("/bootstrap-assets/current/scripts/bootstrap.sh", services[name]["entrypoint"])
        storage = services["storage-init"]
        self.assertEqual(["python", "-m", "openconnect_knowledge.storage_account_init"], storage["entrypoint"])
        self.assertEqual("worker-tls:9443", storage["environment"]["OC_STORAGE_BOOTSTRAP_ENDPOINT"])
        self.assertEqual("/run/worker-tls/current/ca.crt", storage["environment"]["OC_STORAGE_BOOTSTRAP_CA_FILE"])
        self.assertEqual("service_healthy", storage["depends_on"]["worker-tls"]["condition"])
        self.assertEqual("service_completed_successfully", storage["depends_on"]["minio-app-credential-init"]["condition"])
        for target in ("/run/worker-tls", "/run/openconnect-minio-root", "/run/openconnect-minio-app"):
            mount = next(m for m in storage["volumes"] if m["target"] == target)
            self.assertTrue(mount["read_only"])

    def test_meta_only_compose_does_not_require_local_inference_digest(self) -> None:
        values = dict(self._env_values)
        values.pop("CLOUD_INFERENCE_MODEL_DIGEST", None)
        env_file = self._tmp_path / "meta-only.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True,
        )
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotIn("inference-model-init", json.loads(result.stdout)["services"])
        fallback = subprocess.run(
            ["docker", "compose", "--profile", "local-fallback", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        command = json.loads(fallback.stdout)["services"]["inference-model-init"]["command"]
        self.assertEqual("", command[command.index("--digest") + 1])

    def test_production_edge_certificate_mount_cannot_create_missing_host_path(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        edge = services["edge"]
        mount = next(m for m in edge["volumes"] if m["target"] == "/run/edge-tls")
        self.assertEqual("volume", mount["type"])
        self.assertTrue(mount["read_only"])
        legacy = next(m for m in services["public-cert-init"]["volumes"] if m["target"] == "/legacy")
        self.assertEqual("bind", legacy["type"])
        self.assertTrue(legacy["read_only"])
        self.assertFalse(legacy.get("bind", {}).get("create_host_path", False))
        self.assertEqual("service_completed_successfully", edge["depends_on"]["public-cert-init"]["condition"])
        self.assertEqual("service_healthy", services["public-cert-init"]["depends_on"]["acme-http"]["condition"])
        self.assertEqual("service_completed_successfully", services["public-cert-renew"]["depends_on"]["public-cert-init"]["condition"])
        standard = (ROOT / "infra/beta/edge.conf").read_text(encoding="utf-8")
        production = (ROOT / "infra/beta/edge-production.conf").read_text(encoding="utf-8")
        self.assertEqual(standard, production.replace("/run/edge-tls/current/", "/run/edge-tls/"))

    def test_production_acme_does_not_require_a_host_certificate(self) -> None:
        values = dict(self._env_values)
        values.pop("OC_BETA_EDGE_TLS_DIR", None)
        env_file = self._tmp_path / "automatic-acme.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        legacy = next(m for m in services["public-cert-init"]["volumes"] if m["target"] == "/legacy")
        self.assertEqual("/dev/null", legacy["source"])
        self.assertEqual("80", str(services["acme-http"]["ports"][0]["published"]))
        self.assertEqual("443", str(services["edge"]["ports"][0]["published"]))

    def test_production_firebase_credentials_are_optional_and_do_not_create_host_paths(self) -> None:
        values = dict(self._env_values)
        values.pop("OC_BETA_IMESSAGING_SECRETS_DIR", None)
        env_file = self._tmp_path / "optional-firebase.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        worker = json.loads(result.stdout)["services"]["worker-imessaging"]
        mount = next(m for m in worker["volumes"] if m["target"] == "/run/imessaging-secrets")
        self.assertEqual("bind", mount["type"])
        self.assertEqual("/dev/null", mount["source"])
        self.assertTrue(mount["read_only"])
        self.assertFalse(mount.get("bind", {}).get("create_host_path", False))
        self.assertEqual("/run/imessaging-secrets/fcm-service-account.json", worker["environment"]["OC_IMESSAGING_FCM_CREDENTIALS_PATH"])
        configured = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        configured_worker = json.loads(configured.stdout)["services"]["worker-imessaging"]
        configured_mount = next(m for m in configured_worker["volumes"] if m["target"] == "/run/imessaging-secrets")
        self.assertTrue(os.path.samefile(self._env_values["OC_BETA_IMESSAGING_SECRETS_DIR"], configured_mount["source"]))
        self.assertFalse(configured_mount.get("bind", {}).get("create_host_path", False))

    def test_production_private_network_defaults_reserve_waf_and_keep_metering_enabled(self) -> None:
        import ipaddress

        values = dict(self._env_values)
        for name in ("OC_BETA_PRIVATE_SUBNET", "OC_BETA_PRIVATE_DYNAMIC_RANGE", "OC_BETA_WAF_PRIVATE_IP", "OC_KOKORO_CLOUD_CONSUMPTION_ENABLED"):
            values.pop(name, None)
        env_file = self._tmp_path / "generated-network.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        config = json.loads(result.stdout)
        ipam = config["networks"]["beta-private"]["ipam"]["config"][0]
        subnet = ipaddress.ip_network(ipam["subnet"])
        dynamic = ipaddress.ip_network(ipam["ip_range"])
        waf = ipaddress.ip_address(config["services"]["waf"]["networks"]["beta-private"]["ipv4_address"])
        self.assertTrue(dynamic.subnet_of(subnet))
        self.assertIn(waf, subnet)
        self.assertNotIn(waf, dynamic)
        for name in ("documentation-site", "application-gateway"):
            setting = "OpenConnect__Cloud__Forwarding__TrustedProxyAddress" if name == "documentation-site" else "OpenConnect__Assistant__Forwarding__TrustedProxyAddress"
            self.assertEqual(str(waf), config["services"][name]["environment"][setting])
        self.assertEqual("true", config["services"]["worker-kokoro-cloud"]["environment"]["OPENCONNECT_CLOUD_CONSUMPTION_ENABLED"])

    def test_production_outbox_identity_does_not_require_operator_value(self) -> None:
        values = dict(self._env_values)
        values.pop("OC_BETA_OUTBOX_SUPERVISOR_TENANT", None)
        env_file = self._tmp_path / "generated-outbox.env"
        write_env_file(env_file, values)
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        identity = services["outbox-identity-init"]
        worker = services["outbox-dispatcher"]
        self.assertEqual("none", identity["network_mode"])
        self.assertEqual("", identity["environment"]["OC_BETA_OUTBOX_SUPERVISOR_TENANT"])
        self.assertEqual("service_completed_successfully", worker["depends_on"]["outbox-identity-init"]["condition"])
        self.assertEqual("/run/openconnect-outbox/tenant-ulid", worker["environment"]["OPENCONNECT_OUTBOX_TENANT_FILE"])
        self.assertTrue(next(m for m in worker["volumes"] if m["target"] == "/run/openconnect-outbox")["read_only"])

    def test_production_telemetry_uses_packaged_runtime_health_probe(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        telemetry = json.loads(result.stdout)["services"]["telemetry"]
        probe = telemetry["healthcheck"]["test"]
        self.assertEqual(["CMD", "/bootstrap-assets/current/bin/busybox", "wget", "-q", "-O", "/dev/null", "http://127.0.0.1:13133/"], probe)
        self.assertTrue(next(m for m in telemetry["volumes"] if m["target"] == "/bootstrap-assets")["read_only"])
        self.assertEqual("service_completed_successfully", telemetry["depends_on"]["bootstrap-assets-init"]["condition"])
        config = (ROOT / "infra/beta/otel-collector.yaml").read_text(encoding="utf-8")
        self.assertIn("limit_mib: 128", config)
        self.assertIn("spike_limit_mib: 32", config)

    def test_production_clamav_uses_packaged_bootstrap_assets(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        for name in ("clamav-database-init", "clamav"):
            service = services[name]
            self.assertEqual("service_completed_successfully", service["depends_on"]["bootstrap-assets-init"]["condition"])
            mount = next(m for m in service["volumes"] if m["target"] == "/bootstrap-assets")
            self.assertTrue(mount["read_only"])
        self.assertIn("/bootstrap-assets/current/scripts/freshclam-entrypoint.sh", services["clamav-database-init"]["entrypoint"])
        self.assertEqual({"beta-clamav-private"}, set(services["clamav-database-init"]["networks"]))
        self.assertEqual({"beta-clamav-private", "beta-egress"}, set(services["clamav-egress"]["networks"]))
        self.assertEqual("clamav", services["clamav-egress"]["environment"]["OC_EGRESS_TARGET"])
        self.assertTrue(all(mount["type"] != "bind" for mount in services["clamav-database-init"]["volumes"]))
        self.assertEqual("none", services["clamav"]["network_mode"])
        self.assertEqual("service_healthy", services["clamav-refresh"]["depends_on"]["clamav"]["condition"])
        refresh = services["clamav-refresh"]
        self.assertTrue(next(m for m in refresh["volumes"] if m["target"] == "/run/clamav")["read_only"])
        self.assertIn("/proc/1/comm", refresh["healthcheck"]["test"][1])
        self.assertIn("clamdscan", refresh["healthcheck"]["test"][1])
        self.assertIn("--config-file=/bootstrap-assets/current/document/clamd.conf", services["clamav"]["entrypoint"])
        self.assertIn("--config-file=/bootstrap-assets/current/document/clamd.conf", services["clamav"]["healthcheck"]["test"])

    def test_production_clamav_offline_override_requires_existing_read_only_files(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "-f", str(ROOT / "docker-compose-beta-offline-clamav.yml"),
             "config", "--format", "json"], cwd=ROOT, env=build_clean_subprocess_env(),
            capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        importer = services["clamav-database-init"]
        self.assertEqual("none", importer["network_mode"])
        self.assertNotIn("clamav-egress", importer["depends_on"])
        self.assertIn("/bootstrap-assets/current/scripts/provision_clamav.py", importer["entrypoint"])
        for target in ("/source", "/config/signatures.json"):
            mount = next(m for m in importer["volumes"] if m["target"] == target)
            self.assertEqual("bind", mount["type"])
            self.assertTrue(mount["read_only"])
            self.assertFalse(mount.get("bind", {}).get("create_host_path", False))
        self.assertNotIn("clamav-refresh", services)
        self.assertNotIn("clamav-egress", services)

    def test_meta_proxy_token_binds_never_create_host_paths(self) -> None:
        for compose in (COMPOSE_FILE,):
            result = subprocess.run(
                ["docker", "compose", "--env-file", str(self._env_file), "-f", str(compose),
                 "config", "--format", "json"],
                cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
            )
            config = json.loads(result.stdout)
            for name in ("meta-egress", "worker-inference", "worker-transcription"):
                mounts = [mount for mount in config["services"][name]["volumes"]
                          if mount["target"] == "/run/openconnect-meta/proxy-token"]
                self.assertEqual(1, len(mounts), (compose, name))
                self.assertEqual("bind", mounts[0]["type"])
                self.assertTrue(mounts[0]["read_only"])
                self.assertFalse(mounts[0].get("bind", {}).get("create_host_path", False))

    def test_production_meta_token_is_generated_and_shared_read_only(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        services = json.loads(result.stdout)["services"]
        self.assertEqual("none", services["meta-token-init"]["network_mode"])
        self.assertEqual("service_completed_successfully", services["meta-egress"]["depends_on"]["meta-token-init"]["condition"])
        for name in ("meta-egress", "worker-inference", "worker-transcription"):
            mounts = [mount for mount in services[name]["volumes"]
                      if mount["target"] == "/run/openconnect-meta-token"]
            self.assertEqual(1, len(mounts), name)
            self.assertEqual("volume", mounts[0]["type"])
            self.assertTrue(mounts[0]["read_only"])

    def test_document_initializer_is_isolated_and_uses_packaged_configuration(self) -> None:
        initializer = self.default_config["services"]["document-model-init"]
        self.assertIn("first-start-if-missing", initializer["command"])
        self.assertIn("beta-init-egress", initializer.get("networks") or {})
        self.assertFalse(any(mount.get("target") in ("/input/assets", "/config/serve.json")
                             for mount in initializer["volumes"]))
        worker = self.default_config["services"]["worker-document"]
        self.assertEqual("none", worker["network_mode"])
        self.assertEqual("/app/workers/document-intelligence/config/beta.json",
                         worker["environment"]["OC_DOCUMENT_CONFIG_PATH"])

    def test_liveui_initializer_downloads_without_a_host_model_mount(self) -> None:
        initializer = self.default_config["services"]["liveui-model-init"]
        self.assertIn("first-start-if-missing", initializer["command"])
        self.assertIn("beta-init-egress", initializer.get("networks") or {})
        self.assertFalse(any(mount.get("target") == "/input/liveui.gguf" for mount in initializer["volumes"]))
        worker = self.default_config["services"]["worker-liveui"]
        self.assertNotIn("beta-init-egress", worker.get("networks") or {})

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

    def test_meta_overlay_isolates_worker_and_uses_provider_contract(self) -> None:
        values = dict(self._env_values)
        values.update(CLOUD_INFERENCE_PROVIDER="meta-model-api", CLOUD_INFERENCE_CONTRACT_VERSION="meta-contract-v1",
                      CLOUD_INFERENCE_MODEL_ID="muse-spark-1.3", OC_BETA_META_CONTRACT_FILE=str(self._env_file),
                      OC_BETA_META_API_KEY_FILE=str(self._env_file), OC_BETA_META_PROXY_TOKEN_FILE=str(self._env_file))
        for key in ("OC_BETA_INFERENCE_SOURCE_FILE", "CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED",
                    "CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED"):
            values.pop(key, None)
        env_file = self._tmp_path / "meta-compose.env"
        write_env_file(env_file, values)
        result = subprocess.run(["docker", "compose", "--env-file", str(env_file), "-f", str(COMPOSE_FILE),
                                 "-f", str(ROOT / "docker-compose-beta-meta.yml"), "config", "--format", "json"],
                                cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True)
        config = json.loads(result.stdout)
        services = config["services"]
        self.assertNotIn("inference-model-init", services)
        self.assertIn("meta-egress", services)
        worker = services["worker-inference"]
        gateway = services["cloud-gateway"]
        self.assertEqual("meta-model-api", worker["environment"]["OPENCONNECT_CLOUD_INFERENCE_PROVIDER"])
        self.assertEqual("meta-contract-v1", worker["environment"]["OPENCONNECT_CLOUD_CONTRACT_VERSION"])
        self.assertEqual("meta-model-api", gateway["environment"]["CLOUD_INFERENCE_PROVIDER"])
        self.assertEqual({"beta-private", "beta-meta-private"}, set(worker["networks"]))
        self.assertEqual({"beta-meta-private", "beta-meta-egress"}, set(services["meta-egress"]["networks"]))
        self.assertTrue(config["networks"]["beta-meta-egress"]["enable_ipv6"])
        self.assertNotIn("ports", services["meta-egress"])
        self.assertEqual({"meta-egress"}, set(worker["depends_on"]))
        self.assertTrue(config["networks"]["beta-meta-private"]["internal"])
        for service in (worker, gateway):
            self.assertFalse(any(volume.get("target") == "/models" for volume in service["volumes"]))
        self.assertTrue(all(volume.get("read_only") for volume in services["meta-egress"]["volumes"]))

    def test_meta_preflight_requires_explicit_overlay_selection(self) -> None:
        git = shutil.which("git")
        sh = shutil.which("sh")
        if not sh and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            sh = str(candidate) if candidate.is_file() else None
        if not sh:
            self.skipTest("POSIX shell unavailable")
        values = dict(self._env_values)
        values.update(CLOUD_INFERENCE_PROVIDER="meta-model-api", CLOUD_INFERENCE_CONTRACT_VERSION="meta-contract-v1",
                      CLOUD_INFERENCE_MODEL_ID="muse-spark-1.3", OC_BETA_META_CONTRACT_FILE="/contract",
                      OC_BETA_META_API_KEY_FILE="/key", OC_BETA_META_PROXY_TOKEN_FILE="/token",
                      CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS="1048576")
        for key in ("OC_BETA_INFERENCE_SOURCE_FILE", "CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED",
                    "CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED"):
            values.pop(key, None)
        env_file = self._tmp_path / "meta-preflight.env"
        write_env_file(env_file, values)
        command = [sh, "scripts/beta/preflight.sh", "--env-file", env_file.as_posix(), "--skip-file-checks"]
        result = subprocess.run(command + ["--meta-overlay"], cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        values["CLOUD_INFERENCE_MODEL_ID"] = "muse-spark-1.3-contributor"
        write_env_file(env_file, values)
        contributor = subprocess.run(command + ["--meta-overlay"], cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(0, contributor.returncode, contributor.stdout + contributor.stderr)
        result = subprocess.run(command, cwd=ROOT, capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        local_values = dict(self._env_values, CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS="1048576")
        local_env_file = self._tmp_path / "local-inference-invalid-context.env"
        write_env_file(local_env_file, local_values)
        local = subprocess.run([sh, "scripts/beta/preflight.sh", "--env-file", local_env_file.as_posix(), "--skip-file-checks"],
                               cwd=ROOT, capture_output=True, text=True)
        self.assertNotEqual(0, local.returncode)
        self.assertIn("CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS", local.stderr)

    def test_preflight_rejects_invalid_scanner_freshness_limits(self) -> None:
        git = shutil.which("git")
        sh = shutil.which("sh")
        if not sh and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            sh = str(candidate) if candidate.is_file() else None
        if not sh:
            self.skipTest("POSIX shell unavailable")
        env_file = self._tmp_path / "freshness-preflight.env"
        for value in ("0", "604801", "invalid"):
            values = dict(self._env_values)
            values["OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS"] = value
            write_env_file(env_file, values)
            result = subprocess.run([sh, "scripts/beta/preflight.sh", "--env-file", env_file.as_posix(), "--skip-file-checks"],
                                    cwd=ROOT, capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS", result.stderr)

    def test_required_services_present_in_default_graph(self) -> None:
        default_services = set(self.default_config["services"].keys())
        missing = REQUIRED_DEFAULT_SERVICES - default_services
        self.assertFalse(missing, f"Missing required services in default graph: {sorted(missing)}")

        for name in REQUIRED_DEFAULT_SERVICES:
            svc = self.default_config["services"][name]
            self.assertFalse(svc.get("profiles"), f"Required service '{name}' must not be hidden behind profiles")

        for name in ("inference-model-init", "transcription-model-init"):
            self.assertNotIn(name, default_services)
            self.assertEqual(["local-fallback"], self.all_config["services"][name].get("profiles"))

        self.assertNotIn("beta-acceptance", default_services)
        self.assertIn("beta-acceptance", self.all_config["services"])
        self.assertEqual(["test"], self.all_config["services"]["beta-acceptance"].get("profiles"))

    def test_application_key_certificate_is_separate_read_only_mount(self) -> None:
        service = self.default_config["services"]["application-gateway"]
        env = service["environment"]
        self.assertEqual("/run/openconnect-app-key/identity-signing-key", env["OpenConnect__Assistant__Identity__SigningKeyFile"])
        self.assertNotIn("OpenConnect__Assistant__Model__ApiKeyFile", env)
        self.assertNotIn("OpenConnect__Assistant__Model__ApiKey", env)
        self.assertEqual("/run/openconnect-app-key/certificate.pfx", env["OpenConnect__Assistant__DataProtectionCertificatePath"])
        self.assertEqual("/run/openconnect-app-key/password", env["OpenConnect__Assistant__DataProtectionCertificatePasswordFile"])
        mount = next(v for v in service["volumes"] if v["target"] == "/run/openconnect-app-key")
        self.assertTrue(mount["read_only"])

    def test_beta_dotnet_runtime_images_use_reachable_signed_package_mirror(self) -> None:
        for directory in ("site/OpenConnect.Docs", "site/OpenConnect.Docs.AssistantHost"):
            dockerfile = (ROOT / directory / "Dockerfile").read_text(encoding="utf-8")
            runtime = dockerfile.split("FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@", 1)[1]
            self.assertIn("https://azure.archive.ubuntu.com/ubuntu/", runtime, directory)
            self.assertIn("/etc/apt/sources.list.d/ubuntu.sources", runtime, directory)
            self.assertIn("apt-get update --error-on=any", runtime, directory)
            self.assertIn("Acquire::Retries=3", runtime, directory)
            self.assertNotIn("--allow-unauthenticated", runtime, directory)

    def test_application_image_includes_persistence_and_assistant_content(self) -> None:
        directory = ROOT / "site/OpenConnect.Docs.AssistantHost"
        dockerfile = (directory / "Dockerfile").read_text(encoding="utf-8")
        allowed = set((directory / "Dockerfile.dockerignore").read_text(encoding="utf-8").splitlines())
        self.assertIn("!src/OpenConnect.Persistence.EFCore/**", allowed)
        self.assertIn("!site/OpenConnect.Docs/Content/**", allowed)
        self.assertIn("COPY site/OpenConnect.Docs/Content/ site/OpenConnect.Docs/Content/", dockerfile)
        self.assertIn("test -s /out/Content/v1/getting-started.md", dockerfile)
        self.assertIn("apt-get install -y --no-install-recommends curl", dockerfile)
        self.assertIn("chown -R app:app /home/app/.aspnet", dockerfile)

    def test_outbox_image_context_contains_transitive_project_references(self) -> None:
        directory = ROOT / "src/OpenConnect.WorkerHosts.Outbox"
        dockerfile = (directory / "Dockerfile").read_text(encoding="utf-8")
        allowed = set((directory / "Dockerfile.dockerignore").read_text(encoding="utf-8").splitlines())
        pending = [directory / "OpenConnect.WorkerHosts.Outbox.csproj"]
        visited = set()
        while pending:
            project = pending.pop().resolve()
            if project in visited:
                continue
            visited.add(project)
            project_directory = project.parent.relative_to(ROOT).as_posix()
            self.assertIn(f"!{project_directory}/**", allowed)
            self.assertIn(f"COPY {project_directory}/", dockerfile)
            for reference in ET.parse(project).iter("ProjectReference"):
                pending.append((project.parent / reference.attrib["Include"].replace("\\", "/")).resolve())
        self.assertIn("--locked-mode", dockerfile)
        self.assertIn("--no-restore", dockerfile)

    def test_messaging_worker_receives_broker_endpoint_and_separate_credentials(self) -> None:
        env = self.default_config["services"]["worker-imessaging"]["environment"]
        self.assertEqual("nats://nats:4222", env["OPENCONNECT_NATS_URL"])
        self.assertEqual(self._env_values["NATS_APP_USER"], env["OC_IMESSAGING_NATS_USER"])
        self.assertEqual(self._env_values["NATS_APP_PASSWORD"], env["OC_IMESSAGING_NATS_PASSWORD"])
        self.assertEqual("true", env["OC_IMESSAGING_NATS_REQUIRED"])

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
        self.assertEqual("service_completed_successfully", nats_svc["depends_on"]["nats-volume-init"]["condition"])
        initializer = self.default_config["services"]["nats-volume-init"]
        self.assertEqual(["CHOWN"], initializer["cap_add"])
        self.assertEqual("none", initializer["network_mode"])

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_postgres_fresh_volume_bootstrap_and_populated_restart(self) -> None:
        project = "oc-postgres-service-" + uuid.uuid4().hex[:12]
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE)]
        clean_env = build_clean_subprocess_env()

        def run(args):
            return subprocess.run(args, cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)

        try:
            run(compose + ["up", "-d", "--wait", "--wait-timeout", "90", "postgres"])
            run(compose + ["run", "--rm", "--no-deps", "database-init"])
            container = run(compose + ["ps", "-q", "postgres"]).stdout.strip()
            user, database = self._env_values["POSTGRES_USER"], self._env_values["POSTGRES_APP_DB"]
            psql = ["docker", "exec", container, "psql", "-U", user, "-d", database, "-v", "ON_ERROR_STOP=1"]
            run(psql + ["-c", "CREATE TABLE beta_fixture (value text NOT NULL); INSERT INTO beta_fixture VALUES ('preserved');"])
            run(compose + ["stop", "postgres"])
            run(compose + ["up", "-d", "--wait", "--wait-timeout", "90", "postgres"])
            run(compose + ["run", "--rm", "--no-deps", "database-init"])
            container = run(compose + ["ps", "-q", "postgres"]).stdout.strip()
            result = run(["docker", "exec", container, "psql", "-U", user, "-d", database, "-tAc", "SELECT value FROM beta_fixture"])
            self.assertEqual("preserved", result.stdout.strip())
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_MIGRATION_INTEGRATION") == "1", "requires disposable Docker services")
    def test_database_migrations_and_catalog_bootstrap_repeat_on_populated_database(self) -> None:
        project = "oc-migrations-" + uuid.uuid4().hex[:12]
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  cloud-migrate:\n    image: openconnect-beta-docs-validation:local\n"
                            "  catalog-init:\n    image: openconnect-beta-docs-validation:local\n"
                            "  application-migrate:\n    image: openconnect-beta-app-validation:local\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()

        def run(args):
            result = subprocess.run(args, cwd=ROOT, env=clean_env, capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            return result

        try:
            run(compose + ["up", "-d", "--wait", "--wait-timeout", "90", "postgres"])
            for service in ("database-init", "cloud-migrate", "application-migrate", "catalog-init"):
                run(compose + ["run", "--rm", "--no-deps", service])
            container = run(compose + ["ps", "-q", "postgres"]).stdout.strip()
            user = self._env_values["POSTGRES_USER"]
            cloud, app = self._env_values["POSTGRES_CLOUD_DB"], self._env_values["POSTGRES_APP_DB"]
            def query(database, sql):
                return run(["docker", "exec", container, "psql", "-U", user, "-d", database, "-tAc", sql]).stdout.strip()
            self.assertEqual("3", query(cloud, "SELECT count(*) FROM cloud.worker_deployments"))
            self.assertEqual("1", query(app, "SELECT count(*) FROM information_schema.tables WHERE table_schema='openconnect' AND table_name='Outbox'"))
            run(compose + ["stop", "postgres"])
            run(compose + ["up", "-d", "--wait", "--wait-timeout", "90", "postgres"])
            for service in ("database-init", "cloud-migrate", "application-migrate", "catalog-init"):
                run(compose + ["run", "--rm", "--no-deps", service])
            container = run(compose + ["ps", "-q", "postgres"]).stdout.strip()
            self.assertEqual("3", query(cloud, "SELECT count(*) FROM cloud.worker_deployments"))
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            override.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_NATS_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_nats_fresh_volume_and_populated_restart(self) -> None:
        project = "oc-nats-volume-" + uuid.uuid4().hex[:12]
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE)]
        clean_env = build_clean_subprocess_env()

        def run(args):
            return subprocess.run(args, cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)

        try:
            run(compose + ["up", "-d", "--wait", "nats"])
            container = run(compose + ["ps", "-q", "nats"]).stdout.strip()
            self.assertTrue(container)
            nats_box = ["docker", "run", "--rm", "--network", f"container:{container}"]
            anonymous = nats_box + ["--entrypoint", "nats", "natsio/nats-box:0.19.7", "--server", "nats://127.0.0.1:4222",
                                    "--timeout", "2s", "stream", "ls", "--json"]
            self.assertNotEqual(0, subprocess.run(anonymous, cwd=ROOT, env=clean_env, capture_output=True, text=True).returncode)
            invalid = nats_box + ["--entrypoint", "nats", "natsio/nats-box:0.19.7", "--server", "nats://127.0.0.1:4222",
                                  "--user", "invalid-user", "--password", "invalid-password", "--timeout", "2s", "stream", "ls", "--json"]
            self.assertNotEqual(0, subprocess.run(invalid, cwd=ROOT, env=clean_env, capture_output=True, text=True).returncode)
            script = ROOT / "scripts/beta/bootstrap.sh"
            bootstrap = nats_box + ["-v", f"{script}:/bootstrap.sh:ro", "-e", "NATS_URL=nats://127.0.0.1:4222",
                "-e", f"NATS_BOOTSTRAP_USER={self._env_values['NATS_BOOTSTRAP_USER']}",
                "-e", f"NATS_BOOTSTRAP_PASSWORD={self._env_values['NATS_BOOTSTRAP_PASSWORD']}",
                "--entrypoint", "sh", "natsio/nats-box:0.19.7", "/bootstrap.sh", "--mode", "broker"]
            run(bootstrap)
            nats = nats_box + ["--entrypoint", "nats", "natsio/nats-box:0.19.7", "--server", "nats://127.0.0.1:4222",
                "--user", self._env_values["NATS_BOOTSTRAP_USER"], "--password", self._env_values["NATS_BOOTSTRAP_PASSWORD"]]
            run(nats + ["pub", "oc.v1.notifications.inapp", "fixture"])
            run(compose + ["stop", "nats"])
            run(compose + ["run", "--rm", "--no-deps", "nats-volume-init"])
            run(compose + ["up", "-d", "--wait", "nats"])
            container = run(compose + ["ps", "-q", "nats"]).stdout.strip()
            nats[4] = f"container:{container}"
            info = json.loads(run(nats + ["stream", "info", "OC_NOTIFICATIONS", "--json"]).stdout)
            self.assertEqual(1, info["state"]["messages"])
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_NATS_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_nats_initializer_preserves_populated_volume_with_unexpected_owner(self) -> None:
        project = "oc-nats-guard-" + uuid.uuid4().hex[:12]
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE)]
        clean_env = build_clean_subprocess_env()
        volume = f"{project}_oc_beta_nats_data"
        try:
            subprocess.run(compose + ["create", "nats"], cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)
            subprocess.run(["docker", "run", "--rm", "--network", "none", "-v", f"{volume}:/data",
                            "--entrypoint", "sh", "python:3.12-slim", "-c", "printf fixture > /data/marker"],
                           capture_output=True, text=True, check=True)
            result = subprocess.run(compose + ["run", "--rm", "--no-deps", "nats-volume-init"],
                                    cwd=ROOT, env=clean_env, capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("existing data has unexpected ownership; preserved", result.stderr)
            check = subprocess.run(["docker", "run", "--rm", "--network", "none", "-v", f"{volume}:/data:ro",
                                    "--entrypoint", "sh", "python:3.12-slim", "-c", "stat -c %u /data && cat /data/marker"],
                                   capture_output=True, text=True, check=True)
            self.assertEqual("0\nfixture", check.stdout.strip())
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_storage_and_document_initializers_start_and_preserve_existing_volumes(self) -> None:
        project = "oc-storage-volume-" + uuid.uuid4().hex[:12]
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()
        volumes = [("oc_beta_minio_data", "65532:65532"), ("oc_beta_document_models", "10001:10001"),
                   ("oc_beta_document_api_socket", "10001:10001"), ("oc_beta_clamav_socket", "100:101"),
                   ("oc_beta_clamav_database", "100:101")]

        def run(args):
            return subprocess.run(args, cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)

        try:
            for service in ("minio-volume-init", "document-volume-init"):
                run(compose + ["run", "--rm", "--no-deps", service])
            for name, owner in volumes:
                volume = f"{project}_{name}"
                run(["docker", "run", "--rm", "--network", "none", "--user", owner, "-v", f"{volume}:/data",
                     "--entrypoint", "sh", "python:3.12-slim", "-c", "printf fixture > /data/marker"])
            for service in ("minio-volume-init", "document-volume-init"):
                run(compose + ["run", "--rm", "--no-deps", service])
            for name, owner in volumes:
                result = run(["docker", "run", "--rm", "--network", "none", "--user", owner, "-v", f"{project}_{name}:/data:ro",
                              "--entrypoint", "sh", "python:3.12-slim", "-c", "stat -c %u:%g /data && cat /data/marker"])
                self.assertEqual(f"{owner}\nfixture", result.stdout.strip())
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            override.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_storage_and_document_initializers_reject_unexpected_populated_volumes(self) -> None:
        project = "oc-storage-guard-" + uuid.uuid4().hex[:12]
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()
        try:
            subprocess.run(compose + ["create", "minio-volume-init", "document-volume-init"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True, check=True)
            for volume in ("oc_beta_minio_data", "oc_beta_document_api_socket"):
                subprocess.run(["docker", "run", "--rm", "--network", "none", "-v", f"{project}_{volume}:/data",
                                "--entrypoint", "sh", "python:3.12-slim", "-c", "printf fixture > /data/marker"],
                               capture_output=True, text=True, check=True)
            for service in ("minio-volume-init", "document-volume-init"):
                result = subprocess.run(compose + ["run", "--rm", "--no-deps", service], cwd=ROOT,
                                        env=clean_env, capture_output=True, text=True)
                self.assertNotEqual(0, result.returncode)
                self.assertIn("existing data has unexpected ownership; preserved", result.stderr)
            for volume in ("oc_beta_minio_data", "oc_beta_document_api_socket", "oc_beta_document_models", "oc_beta_clamav_socket", "oc_beta_clamav_database"):
                script = "stat -c %u:%g /data" + (" && cat /data/marker" if volume in ("oc_beta_minio_data", "oc_beta_document_api_socket") else "")
                result = subprocess.run(["docker", "run", "--rm", "--network", "none", "-v", f"{project}_{volume}:/data:ro",
                                         "--entrypoint", "sh", "python:3.12-slim", "-c", script], capture_output=True, text=True, check=True)
                self.assertTrue(result.stdout.startswith("0:0\n"))
                if "marker" in script:
                    self.assertIn("fixture", result.stdout)
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            override.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_minio_starts_on_fresh_volume_and_restarts(self) -> None:
        project = "oc-minio-service-" + uuid.uuid4().hex[:12]
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE)]
        clean_env = build_clean_subprocess_env()
        try:
            for _ in range(2):
                result = subprocess.run(compose + ["up", "-d", "--wait", "--wait-timeout", "90", "minio"], cwd=ROOT,
                                        env=clean_env, capture_output=True, text=True)
                if result.returncode:
                    logs = subprocess.run(compose + ["logs", "minio-volume-init", "minio"], cwd=ROOT,
                                          env=clean_env, capture_output=True, text=True)
                    self.fail(result.stderr + logs.stdout + logs.stderr)
                container = subprocess.run(compose + ["ps", "-q", "minio"], cwd=ROOT, env=clean_env,
                                           capture_output=True, text=True, check=True).stdout.strip()
                state = subprocess.run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container],
                                       capture_output=True, text=True, check=True).stdout.strip()
                self.assertEqual("healthy", state)
                subprocess.run(compose + ["stop", "minio"], cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_model_init_images_can_write_fresh_and_populated_volumes_as_nonroot(self) -> None:
        images = ["openconnect-beta-inference-validation:local", "openconnect-beta-liveui-validation:local",
                  "openconnect-beta-transcription-validation:local", "openconnect-beta-kokoro-validation:local",
                  "openconnect-beta-security-validation:local", "openconnect-beta-realtime-validation:local"]
        for image in images:
            with self.subTest(image=image):
                volume = "oc-model-volume-" + uuid.uuid4().hex[:12]
                try:
                    subprocess.run(["docker", "volume", "create", volume], capture_output=True, text=True, check=True)
                    command = ["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                               "-v", f"{volume}:/models", "--entrypoint", "python", image, "-c"]
                    subprocess.run(command + ["from pathlib import Path; Path('/models/fixture').write_text('model-fixture')"],
                                   capture_output=True, text=True, check=True)
                    subprocess.run(command + ["from pathlib import Path; assert Path('/models/fixture').read_text() == 'model-fixture'"],
                                   capture_output=True, text=True, check=True)
                finally:
                    subprocess.run(["docker", "volume", "rm", volume], capture_output=True, text=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_inference_import_is_idempotent_and_rejects_wrong_digest_in_container(self) -> None:
        volume = "oc-model-import-" + uuid.uuid4().hex[:12]
        source = self._tmp_path / f"{volume}.gguf"
        content = b"synthetic model import fixture"
        source.write_bytes(content)
        digest = "sha256:" + hashlib.sha256(content).hexdigest()
        command = ["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                   "-v", f"{volume}:/models", "-v", f"{source}:/input/model.gguf:ro", "--entrypoint", "python",
                   "openconnect-beta-inference-validation:local", "-m", "openconnect_inference.provision_cloud_model",
                   "--source", "/input/model.gguf", "--target", "/models/inference.gguf", "--digest"]
        try:
            subprocess.run(["docker", "volume", "create", volume], capture_output=True, text=True, check=True)
            for _ in range(2):
                subprocess.run(command + [digest, "--license-accepted", "true", "--artifact-reviewed", "true"],
                               capture_output=True, text=True, check=True)
            invalid = subprocess.run(command + ["sha256:" + "0" * 64, "--license-accepted", "true", "--artifact-reviewed", "true"],
                                     capture_output=True, text=True)
            self.assertNotEqual(0, invalid.returncode)
            check = subprocess.run(["docker", "run", "--rm", "--network", "none", "--user", "10001:10001",
                                    "-v", f"{volume}:/models:ro", "--entrypoint", "python", "openconnect-beta-inference-validation:local",
                                    "-c", "from pathlib import Path; print(Path('/models/inference.gguf').read_text())"],
                                   capture_output=True, text=True, check=True)
            self.assertEqual(content.decode(), check.stdout.strip())
        finally:
            source.unlink(missing_ok=True)
            subprocess.run(["docker", "volume", "rm", volume], capture_output=True, text=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_clamav_starts_offline_and_scans_with_a_disposable_signature(self) -> None:
        project = "oc-clam-fixture-" + uuid.uuid4().hex[:12]
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n  clamav:\n    depends_on: !override\n      document-volume-init:\n        condition: service_completed_successfully\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()
        fixture = b"OPENCONNECT_SCANNER_TEST_FIXTURE_ONLY"
        signature = f"OpenConnect-Test:0:*:{fixture.hex()}\n"
        try:
            subprocess.run(compose + ["create", "clamav"], cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)
            subprocess.run(compose + ["run", "--rm", "--no-deps", "document-volume-init"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True, check=True)
            volume = f"{project}_oc_beta_clamav_database"
            subprocess.run(["docker", "run", "--rm", "--network", "none", "-v", f"{volume}:/data", "--entrypoint", "python",
                            "python:3.12-slim", "-c", f"from pathlib import Path; Path('/data/fixture.ndb').write_text({signature!r})"],
                           capture_output=True, text=True, check=True)
            result = subprocess.run(compose + ["up", "-d", "--wait", "--wait-timeout", "90", "clamav"], cwd=ROOT,
                                    env=clean_env, capture_output=True, text=True)
            if result.returncode:
                logs = subprocess.run(compose + ["logs", "document-volume-init", "clamav"], cwd=ROOT,
                                      env=clean_env, capture_output=True, text=True)
                self.fail(result.stderr + logs.stdout + logs.stderr)
            container = subprocess.run(compose + ["ps", "-q", "clamav"], cwd=ROOT, env=clean_env,
                                       capture_output=True, text=True, check=True).stdout.strip()
            subprocess.run(["docker", "exec", container, "sh", "-c", f"printf {fixture.decode()} > /tmp/fixture"],
                           capture_output=True, text=True, check=True)
            scan = subprocess.run(["docker", "exec", container, "clamdscan", "--config-file=/etc/clamav/clamd.conf", "--fdpass", "/tmp/fixture"],
                                  capture_output=True, text=True)
            self.assertEqual(1, scan.returncode, scan.stdout + scan.stderr)
            self.assertIn("OpenConnect-Test", scan.stdout)
            worker_script = (
                "from pathlib import Path; from openconnect_security.malware import SecurityMalwareInspector; "
                "scanner=SecurityMalwareInspector(Path('/run/clamav/clamd.sock')); "
                f"assert scanner.is_ready(); assert scanner.scan_bytes({fixture!r}).outcome == 'detected'"
            )
            subprocess.run(["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                            "--group-add", "101", "-v", f"{project}_oc_beta_clamav_socket:/run/clamav:ro",
                            "--entrypoint", "python", "openconnect-beta-security-validation:local", "-c", worker_script],
                           capture_output=True, text=True, check=True)
            strict_script = (
                "from pathlib import Path; from openconnect_worker_common.security.clamav import ClamAvScanner, MalwareScanUnavailableError\n"
                "try:\n ClamAvScanner(Path('/run/clamav/clamd.sock')).scan(b'probe')\n"
                "except MalwareScanUnavailableError:\n pass\nelse:\n raise AssertionError('undated signatures must fail closed')\n"
            )
            for image in ("openconnect-beta-security-validation:local", "openconnect-beta-document-validation:local"):
                subprocess.run(["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                                "--group-add", "101", "-e", "OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS=604800",
                                "-v", f"{project}_oc_beta_clamav_socket:/run/clamav:ro", "--entrypoint", "python", image, "-c", strict_script],
                               capture_output=True, text=True, check=True)
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            override.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_clamav_with_no_signatures_never_becomes_ready(self) -> None:
        project = "oc-clam-empty-" + uuid.uuid4().hex[:12]
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n  clamav:\n    depends_on: !override\n      document-volume-init:\n        condition: service_completed_successfully\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()
        try:
            result = subprocess.run(compose + ["up", "-d", "--wait", "--wait-timeout", "15", "clamav"], cwd=ROOT,
                                    env=clean_env, capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            container = subprocess.run(compose + ["ps", "-aq", "clamav"], cwd=ROOT, env=clean_env,
                                       capture_output=True, text=True, check=True).stdout.strip()
            self.assertTrue(container)
            state = subprocess.run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container],
                                   capture_output=True, text=True, check=True).stdout.strip()
            self.assertNotEqual("healthy", state)
            logs = subprocess.run(["docker", "logs", container], capture_output=True, text=True, check=True)
            self.assertIn("No supported database files found", logs.stdout + logs.stderr)
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            override.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_clamav_database_import_is_idempotent_and_preserves_conflicting_data(self) -> None:
        project = "oc-clam-import-" + uuid.uuid4().hex[:12]
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(self._env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()
        volume = f"{project}_oc_beta_clamav_database"
        try:
            subprocess.run(compose + ["run", "--rm", "--no-deps", "document-volume-init"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True, check=True)
            for _ in range(2):
                subprocess.run(compose + ["run", "--rm", "--no-deps", "clamav-database-init"], cwd=ROOT, env=clean_env,
                               capture_output=True, text=True, check=True)
            edit = ["docker", "run", "--rm", "--network", "none", "--user", "100:101", "-v", f"{volume}:/data",
                    "--entrypoint", "python", "python:3.12-slim", "-c"]
            subprocess.run(edit + ["from pathlib import Path; Path('/data/main.cvd').write_bytes(b'existing-data')"],
                           capture_output=True, text=True, check=True)
            result = subprocess.run(compose + ["run", "--rm", "--no-deps", "clamav-database-init"], cwd=ROOT,
                                    env=clean_env, capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            subprocess.run(edit + ["from pathlib import Path; assert Path('/data/main.cvd').read_bytes() == b'existing-data'"],
                           capture_output=True, text=True, check=True)
        finally:
            subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            override.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_VOLUME_INTEGRATION") == "1", "requires disposable Docker services")
    def test_clamav_signature_volume_rotation_preserves_prior_set_for_rollback(self) -> None:
        project = "oc-clam-rotate-" + uuid.uuid4().hex[:12]
        first, second = project + "-first", project + "-second"
        override = self._tmp_path / f"{project}.yaml"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n"
                            "volumes:\n  oc_beta_clamav_database:\n    external: true\n    name: ${OC_BETA_CLAMAV_VOLUME_NAME:?required}\n", encoding="utf-8")
        source = self._tmp_path / f"{project}-source"
        source.mkdir()
        manifest = self._tmp_path / f"{project}-manifest.json"
        files = {}
        for name in ("main.cvd", "daily.cvd"):
            content = f"new-{name}".encode()
            (source / name).write_bytes(content)
            files[name] = "sha256:" + hashlib.sha256(content).hexdigest()
        manifest.write_text(json.dumps({"files": files}), encoding="utf-8")
        first_env = dict(self._env_values, OC_BETA_CLAMAV_VOLUME_NAME=first)
        second_env = dict(self._env_values, OC_BETA_CLAMAV_VOLUME_NAME=second,
                          OC_BETA_CLAMAV_SOURCE_DIR=str(source), OC_BETA_CLAMAV_MANIFEST_FILE=str(manifest))
        first_file, second_file = self._tmp_path / f"{project}-first.env", self._tmp_path / f"{project}-second.env"
        write_env_file(first_file, first_env)
        write_env_file(second_file, second_env)
        clean_env = build_clean_subprocess_env()

        def compose(env_file):
            return ["docker", "compose", "-p", project, "--env-file", str(env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]

        def run(args):
            return subprocess.run(args, cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)

        try:
            for volume in (first, second):
                run(["docker", "volume", "create", volume])
            for env_file in (first_file, second_file, first_file):
                run(compose(env_file) + ["run", "--rm", "--no-deps", "document-volume-init"])
                run(compose(env_file) + ["run", "--rm", "--no-deps", "clamav-database-init"])
            for volume, expected in ((first, "synthetic-signature-fixture"), (second, "new-main.cvd")):
                output = run(["docker", "run", "--rm", "--network", "none", "--user", "100:101", "-v", f"{volume}:/data:ro",
                              "--entrypoint", "python", "python:3.12-slim", "-c", "from pathlib import Path; print(Path('/data/main.cvd').read_text())"])
                self.assertEqual(expected, output.stdout.strip())
        finally:
            subprocess.run(compose(first_file) + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                           capture_output=True, text=True)
            for volume in (first, second):
                subprocess.run(["docker", "volume", "rm", volume], capture_output=True, text=True)
            shutil.rmtree(source, ignore_errors=True)
            for path in (override, manifest, first_file, second_file):
                path.unlink(missing_ok=True)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_REAL_SIGNATURE_INTEGRATION") == "1", "downloads disposable official ClamAV signatures")
    def test_clamav_imports_and_loads_official_cvd_in_disposable_stack(self) -> None:
        project = "oc-clam-real-" + uuid.uuid4().hex[:12]
        source_container = project + "-download"
        source_volume = project + "-download-data"
        override = self._tmp_path / f"{project}.yaml"
        source = self._tmp_path / f"{project}-source"
        source.mkdir()
        manifest = self._tmp_path / f"{project}-manifest.json"
        env_file = self._tmp_path / f"{project}.env"
        rotation_manifest = self._tmp_path / f"{project}-rotation-manifest.json"
        rotation_override = self._tmp_path / f"{project}-rotation.yaml"
        rotation_env_file = self._tmp_path / f"{project}-rotation.env"
        rotation_volume = project + "-rotation-data"
        override.write_text("services:\n  document-volume-init:\n    image: openconnect-beta-document-validation:local\n", encoding="utf-8")
        compose = ["docker", "compose", "-p", project, "--env-file", str(env_file), "-f", str(COMPOSE_FILE), "-f", str(override)]
        clean_env = build_clean_subprocess_env()
        try:
            subprocess.run(["docker", "volume", "create", source_volume], capture_output=True, text=True, check=True)
            subprocess.run(["docker", "run", "--name", source_container, "-v", f"{source_volume}:/var/lib/clamav",
                            "--entrypoint", "freshclam", "clamav/clamav:1.4_base@sha256:21622d96b8a7080af7974d99ca60a9e061eff5ff831ed6986d00953fc19ff67f",
                            "--stdout", "--config-file=/etc/clamav/freshclam.conf"], capture_output=True, text=True, check=True, timeout=300)
            subprocess.run(["docker", "cp", f"{source_container}:/var/lib/clamav/.", str(source)],
                           capture_output=True, text=True, check=True)
            names = [name for name in ("main.cvd", "daily.cvd", "bytecode.cvd") if (source / name).is_file()]
            self.assertTrue({"main.cvd", "daily.cvd", "bytecode.cvd"}.issubset(names))
            files = {}
            for name in names:
                with (source / name).open("rb") as reader:
                    files[name] = "sha256:" + hashlib.file_digest(reader, "sha256").hexdigest()
            manifest.write_text(json.dumps({"files": files}), encoding="utf-8")
            values = dict(self._env_values)
            values.update(OC_BETA_CLAMAV_SOURCE_DIR=str(source), OC_BETA_CLAMAV_MANIFEST_FILE=str(manifest))
            write_env_file(env_file, values)
            result = subprocess.run(compose + ["up", "-d", "--wait", "--wait-timeout", "180", "clamav"], cwd=ROOT,
                                    env=clean_env, capture_output=True, text=True)
            if result.returncode:
                logs = subprocess.run(compose + ["logs", "document-volume-init", "clamav-database-init", "clamav"],
                                      cwd=ROOT, env=clean_env, capture_output=True, text=True)
                self.fail(result.stderr + logs.stdout + logs.stderr)
            eicar = b"X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"
            worker_script = (
                "from pathlib import Path; from openconnect_security.malware import SecurityMalwareInspector; "
                "scanner=SecurityMalwareInspector(Path('/run/clamav/clamd.sock')); "
                f"assert scanner.is_ready(); assert scanner.scan_bytes({eicar!r}).outcome == 'detected'"
            )
            worker = ["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                      "--group-add", "101", "-e", "OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS=604800",
                      "-v", f"{project}_oc_beta_clamav_socket:/run/clamav:ro", "--entrypoint", "python",
                      "openconnect-beta-security-validation:local", "-c", worker_script]
            subprocess.run(worker, capture_output=True, text=True, check=True)
            subprocess.run(compose + ["run", "--rm", "--no-deps", "clamav-database-init"], cwd=ROOT,
                           env=clean_env, capture_output=True, text=True, check=True)
            # Exercise a distinct, valid signature set without downloading twice.
            rotation_manifest.write_text(json.dumps({"files": {name: files[name] for name in ("main.cvd", "daily.cvd")}}), encoding="utf-8")
            rotation_override.write_text("volumes:\n  oc_beta_clamav_database:\n    external: true\n    name: ${OC_BETA_CLAMAV_VOLUME_NAME:?required}\n", encoding="utf-8")
            rotation_values = dict(values, OC_BETA_CLAMAV_MANIFEST_FILE=str(rotation_manifest), OC_BETA_CLAMAV_VOLUME_NAME=rotation_volume)
            write_env_file(rotation_env_file, rotation_values)
            rotation_compose = ["docker", "compose", "-p", project, "--env-file", str(rotation_env_file), "-f", str(COMPOSE_FILE),
                                "-f", str(override), "-f", str(rotation_override)]
            subprocess.run(["docker", "volume", "create", rotation_volume], capture_output=True, text=True, check=True)
            for service in ("document-volume-init", "clamav-database-init", "clamav-database-init"):
                subprocess.run(rotation_compose + ["run", "--rm", "--no-deps", service], cwd=ROOT, env=clean_env,
                               capture_output=True, text=True, check=True)
            subprocess.run(rotation_compose + ["up", "-d", "--no-deps", "--force-recreate", "--wait", "--wait-timeout", "180", "clamav"],
                           cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)
            subprocess.run(worker, capture_output=True, text=True, check=True)
            subprocess.run(compose + ["up", "-d", "--no-deps", "--force-recreate", "--wait", "--wait-timeout", "180", "clamav"],
                           cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)
            subprocess.run(worker, capture_output=True, text=True, check=True)
            for volume, expected in ((f"{project}_oc_beta_clamav_database", True), (rotation_volume, False)):
                check = ["docker", "run", "--rm", "--network", "none", "--user", "100:101", "-v", f"{volume}:/data:ro",
                         "--entrypoint", "python", "python:3.12-slim", "-c",
                         f"from pathlib import Path; assert Path('/data/bytecode.cvd').exists() is {expected}"]
                subprocess.run(check, capture_output=True, text=True, check=True)
        finally:
            if env_file.exists():
                subprocess.run(compose + ["down", "--volumes", "--remove-orphans"], cwd=ROOT, env=clean_env,
                               capture_output=True, text=True)
            subprocess.run(["docker", "rm", "-f", source_container], capture_output=True, text=True)
            subprocess.run(["docker", "volume", "rm", source_volume], capture_output=True, text=True)
            subprocess.run(["docker", "volume", "rm", rotation_volume], capture_output=True, text=True)
            shutil.rmtree(source, ignore_errors=True)
            for path in (override, manifest, env_file, rotation_manifest, rotation_override, rotation_env_file):
                path.unlink(missing_ok=True)

    def test_public_edge_restricts_hosts_and_keeps_liveness_available(self) -> None:
        edge = self.default_config["services"]["edge"]
        self.assertEqual(self._env_values["OC_BETA_PUBLIC_HOST"], edge["environment"]["OC_BETA_PUBLIC_HOST"])
        self.assertEqual(["/bin/sh", "/run/openconnect-edge/entrypoint.sh"], edge["entrypoint"])
        config = (ROOT / "infra/beta/edge.conf").read_text(encoding="utf-8")
        self.assertIn("include /tmp/openconnect-public-host.map;", config)
        self.assertEqual(2, config.count("if ($openconnect_public_host = 0) { return 421; }"))
        self.assertIn("location = /health/live", config)

    def test_kokoro_proxy_preserves_websocket_upgrade_and_mtls(self) -> None:
        config = (ROOT / "infra/beta/worker-tls.conf").read_text(encoding="utf-8")
        kokoro = config.split("# Kokoro TTS worker mTLS", 1)[1].split("# Metered Cloud synthesis worker mTLS", 1)[0]
        self.assertIn("ssl_verify_client on;", kokoro)
        self.assertIn("proxy_pass http://worker-kokoro:8080;", kokoro)
        self.assertIn("proxy_set_header Upgrade $http_upgrade;", kokoro)
        self.assertIn("proxy_set_header Connection $connection_upgrade;", kokoro)

    @unittest.skipUnless(os.environ.get("OC_BETA_RUN_WORKER_TLS_INTEGRATION") == "1", "requires disposable Docker services")
    def test_worker_tls_enforces_client_and_server_certificates(self) -> None:
        if not shutil.which("openssl"):
            self.skipTest("OpenSSL is required for test certificates")
        suffix = uuid.uuid4().hex[:12]
        network, upstream, proxy = ("oc-worker-tls-" + suffix + part for part in ("-net", "-upstream", "-proxy"))
        image = "nginx:1.27-alpine@sha256:65645c7bb6a0661892a8b03b89d0743208a18dd2f3f17a54ef4b76fb8e2f2a10"
        clean_env = build_clean_subprocess_env()
        created_network = False
        started = []

        def run(args):
            return subprocess.run(args, cwd=ROOT, env=clean_env, capture_output=True, text=True, check=True)

        try:
            run(["docker", "network", "create", "--internal", network])
            created_network = True
            aliases = ["worker-security", "worker-imessaging", "worker-transcription", "worker-kokoro",
                       "worker-kokoro-cloud", "worker-realtime-voice", "minio"]
            alias_args = [value for alias in aliases for value in ("--network-alias", alias)]
            run(["docker", "run", "-d", "--rm", "--name", upstream, "--network", network, *alias_args,
                 "python:3.12-slim", "python", "-m", "http.server", "8080"])
            started.append(upstream)
            run(["docker", "run", "-d", "--rm", "--name", proxy, "--network", network, "--network-alias", "worker-tls",
                 "--user", "101:101", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true",
                 "--tmpfs", "/tmp:rw,noexec,nosuid,size=32m", "-v", f"{ROOT / 'infra/beta/worker-tls.conf'}:/etc/nginx/nginx.conf:ro",
                 "-v", f"{self._tmp_path / 'worker-tls'}:/run/worker-tls:ro", image, "nginx", "-c", "/etc/nginx/nginx.conf", "-g", "daemon off;"])
            started.append(proxy)
            probe = """
import ssl, urllib.error, urllib.request
from pathlib import Path
base = 'https://worker-tls:8441/'
def context(ca, certificate=None):
    value = ssl.create_default_context(cafile=ca)
    if certificate == 'trusted': value.load_cert_chain('/client/client.crt', '/client/client.key')
    if certificate == 'untrusted': value.load_cert_chain('/untrusted/authority-client.crt', '/untrusted/authority-client.key')
    return value
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context('/ca/server.crt', 'trusted')))
assert opener.open(base, timeout=5).status == 200
for ca, certificate in [('/ca/server.crt', None), ('/ca/server.crt', 'untrusted'), ('/wrong-ca/authority-ca.crt', 'trusted')]:
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context(ca, certificate)))
    try:
        response = opener.open(base, timeout=5)
    except (urllib.error.URLError, ssl.SSLError):
        continue
    raise AssertionError('untrusted connection unexpectedly succeeded')
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context('/ca/server.crt', 'trusted')))
assert opener.open(base, timeout=5).status == 200
"""
            runner = ["docker", "run", "--rm", "--network", network,
                      "-v", f"{self._tmp_path / 'worker-tls'}:/ca:ro",
                      "-v", f"{self._tmp_path / 'docs-worker-tls'}:/client:ro",
                      "-v", f"{self._tmp_path / 'voice-worker'}:/untrusted:ro",
                      "-v", f"{self._tmp_path / 'cloud-gateway'}:/wrong-ca:ro",
                      "--entrypoint", "python", "python:3.12-slim", "-c", probe]
            result = None
            for _ in range(10):
                result = subprocess.run(runner, cwd=ROOT, env=clean_env, capture_output=True, text=True)
                if result.returncode == 0:
                    break
            self.assertIsNotNone(result)
            self.assertEqual(0, result.returncode, result.stderr)
        finally:
            for container in reversed(started):
                subprocess.run(["docker", "stop", container], capture_output=True, text=True)
            if created_network:
                subprocess.run(["docker", "network", "rm", network], capture_output=True, text=True)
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
        self.assertEqual("true", str(docs_env["OpenConnect__SecurityWorker__MutualTlsEnabled"]).lower())
        self.assertEqual("/run/openconnect-docs-worker/client.crt", docs_env["OpenConnect__SecurityWorker__ClientCertificatePath"])
        self.assertEqual("/run/openconnect-docs-worker/client.key", docs_env["OpenConnect__SecurityWorker__ClientKeyPath"])
        self.assertEqual("/run/openconnect-docs-worker/ca.crt", docs_env["OpenConnect__SecurityWorker__ServerCaPath"])

        waf_address = self.default_config["services"]["waf"]["networks"]["beta-private"]["ipv4_address"]
        self.assertEqual(self._env_values["OC_BETA_WAF_PRIVATE_IP"], waf_address)
        self.assertEqual(waf_address, docs_env["OpenConnect__Cloud__Forwarding__TrustedProxyAddress"])
        self.assertEqual(self._env_values["OC_BETA_PUBLIC_HOST"], docs_env["OpenConnect__Cloud__Forwarding__PublicHost"])
        app_env = self.default_config["services"]["application-gateway"].get("environment") or {}
        self.assertEqual(waf_address, app_env["OpenConnect__Assistant__Forwarding__TrustedProxyAddress"])
        self.assertEqual(self._env_values["OC_BETA_PUBLIC_HOST"], app_env["OpenConnect__Assistant__Forwarding__PublicHost"])
        self.assertEqual("true", str(app_env["Workers__MutualTls__Enabled"]).lower())
        self.assertEqual("false", str(app_env["Workers__Transcription__RealtimeLocalOnly"]).lower())
        self.assertEqual("strict-local", app_env["OpenConnect__Privacy__Mode"])
        self.assertEqual("muse-voice-transcribe-1.0", app_env["OpenConnect__ASR_MODEL"])
        self.assertEqual("/run/openconnect-app-worker/client.crt", app_env["Workers__MutualTls__ClientCertificatePath"])
        self.assertEqual("/run/openconnect-app-worker/client.key", app_env["Workers__MutualTls__ClientKeyPath"])
        self.assertEqual("/run/openconnect-app-worker/ca.crt", app_env["Workers__MutualTls__ServerCaPath"])
        app_mounts = self.default_config["services"]["application-gateway"].get("volumes") or []
        self.assertFalse(any(mount.get("target") == "/run/worker-tls" for mount in app_mounts))
        storage_mounts = self.default_config["services"]["storage-init"].get("volumes") or []
        self.assertTrue(any(mount.get("target") == "/run/worker-tls/ca.crt" and mount.get("read_only") for mount in storage_mounts))
        ipam = self.default_config["networks"]["beta-private"]["ipam"]["config"][0]
        network = ipaddress.ip_network(ipam["subnet"])
        dynamic = ipaddress.ip_network(ipam["ip_range"])
        self.assertTrue(dynamic.subnet_of(network))
        self.assertIn(ipaddress.ip_address(waf_address), network)
        self.assertNotIn(ipaddress.ip_address(waf_address), dynamic)

        waf_config = (ROOT / "infra/beta/waf.conf").read_text(encoding="utf-8")
        for route in ("location ^~ /openconnect/v1/", "location ^~ /_blazor", "location / {"):
            block = waf_config.split(route, 1)[1].split("}", 1)[0]
            self.assertIn("proxy_set_header X-Forwarded-Proto $http_x_forwarded_proto;", block)
            self.assertIn("proxy_set_header X-Forwarded-Host $http_x_forwarded_host;", block)
            if route != "location ^~ /openconnect/v1/":
                self.assertIn("proxy_set_header Host documentation-site;", block)

        for service in ("worker-inference", "worker-liveui"):
            health = self.default_config["services"][service]["healthcheck"]["test"][-1]
            path = "/internal/cloud/v1/inference/ready" if service == "worker-inference" else "/health/ready"
            self.assertIn(f"https://{service}:8080{path}", health)
            self.assertIn("server-ca.crt", health)
            self.assertIn("health-client.crt", health)
            self.assertNotIn("authority-client", health)
            compile(health, f"{service} healthcheck", "exec")
            if service == "worker-inference":
                self.assertIn("/run/openconnect-cloud/worker-token", health)
                self.assertIn("Authorization", health)
        worker_pins = [docs_env[f"OpenConnect__Cloud__WorkerTrust__Certificates__{index}__ClientCertificateSha256"] for index in range(3)]
        self.assertEqual(3, len(set(pin.lower() for pin in worker_pins)))
        local_voice = self.default_config["services"]["worker-kokoro"]
        self.assertEqual("false", str(local_voice["environment"]["OPENCONNECT_CLOUD_CONSUMPTION_ENABLED"]).lower())
        voice = self.default_config["services"]["worker-kokoro-cloud"]
        voice_env = voice.get("environment") or {}
        self.assertEqual("true", str(voice_env.get("OPENCONNECT_CLOUD_CONSUMPTION_ENABLED", "")).lower())
        for key in ("OPENCONNECT_CLOUD_AUTHORITY_CA_FILE", "OPENCONNECT_CLOUD_WORKER_CERT_FILE", "OPENCONNECT_CLOUD_WORKER_KEY_FILE"):
            self.assertTrue(voice_env.get(key), f"worker-kokoro missing {key}")
        self.assertTrue(any(mount.get("target") == "/run/openconnect-cloud" and mount.get("read_only") for mount in voice.get("volumes") or []))
        self.assertEqual("https://worker-tls:8446", self.default_config["services"]["cloud-gateway"]["environment"]["CLOUD_VOICE_ORIGIN"])
        gateway_env = self.default_config["services"]["cloud-gateway"]["environment"]
        transcribe_env = self.default_config["services"]["worker-transcription"]["environment"]
        self.assertEqual("https://worker-tls:8443", gateway_env["CLOUD_VOICE_SCREEN_ORIGIN"])
        self.assertEqual("local-model", transcribe_env["TRANSCRIPTION_BACKEND"])
        self.assertEqual("https://api.meta.ai/v1/asr/transcribe", transcribe_env["OC_TRANSCRIPTION_FILE_URL"])
        self.assertEqual("wss://api.meta.ai/v1/asr/realtime", transcribe_env["OC_TRANSCRIPTION_REALTIME_URL"])
        self.assertEqual(transcribe_env["OC_TRANSCRIPTION_MODEL"], gateway_env["CLOUD_VOICE_SCREEN_MODEL_ID"])
        self.assertEqual(transcribe_env["TRANSCRIPTION_MODEL_REVISION"], gateway_env["CLOUD_VOICE_SCREEN_MODEL_REVISION"])
        self.assertEqual(self._env_values["OC_TRANSCRIPTION_MODEL_FINGERPRINT"], gateway_env["CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT"])
        liveui_init = self.default_config["services"]["liveui-model-init"]
        self.assertEqual(["python", "-m", "app.provision_local"], liveui_init["entrypoint"])
        self.assertFalse(any(mount.get("target") == "/input/liveui.gguf" for mount in liveui_init["volumes"]))
        self.assertIn("beta-init-egress", liveui_init.get("networks") or {})
        self.assertNotIn("inference-model-init", self.default_config["services"])
        self.assertNotIn("transcription-model-init", self.default_config["services"])
        fallback_config = subprocess.run(
            ["docker", "compose", "--profile", "local-fallback", "--env-file", str(self._env_file),
             "-f", str(COMPOSE_FILE), "config", "--format", "json"], cwd=ROOT,
            env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        fallback_services = json.loads(fallback_config.stdout)["services"]
        inference_init = fallback_services["inference-model-init"]
        self.assertEqual(["python", "-m", "openconnect_inference.provision_cloud_model"], inference_init["entrypoint"])
        self.assertTrue(any(mount.get("target") == "/input/inference.gguf" and mount.get("read_only") for mount in inference_init["volumes"]))
        inference_dockerfile = (ROOT / "cloud/inference-worker/Dockerfile").read_text(encoding="utf-8")
        self.assertIn("mkdir -p /models && chown 10001:10001 /models", inference_dockerfile)
        self.assertEqual("chatml", gateway_env["CLOUD_INFERENCE_MODEL_FORMAT"])
        self.assertEqual("chatml", self.default_config["services"]["worker-inference"]["environment"]["OPENCONNECT_CLOUD_MODEL_FORMAT"])
        security_init = self.default_config["services"]["security-model-init"]
        security_worker = self.default_config["services"]["worker-security"]
        self.assertEqual(["python", "-m", "openconnect_security.provision_local"], security_init["entrypoint"])
        for service in (security_init, security_worker):
            self.assertFalse(any(mount.get("target") == "/input/security" for mount in service["volumes"]))
            for detector in ("GLINER", "DEBERTA", "QWEN3GUARD", "PADDLEOCR", "YUNET"):
                self.assertEqual("false", str(service["environment"][f"OC_SECURITY_{detector}_ENABLED"]).lower())
        self.assertEqual("true", str(security_worker["environment"]["OC_SECURITY_RULES_ENABLED"]).lower())
        self.assertEqual("true", str(security_worker["environment"]["OC_SECURITY_MALWARE_ENABLED"]).lower())
        self.assertNotIn("beta-init-egress", security_init.get("networks") or {})
        document_init = self.default_config["services"]["document-model-init"]
        self.assertEqual(["python", "-m", "openconnect_document_intelligence.provision_local"], document_init["entrypoint"])
        self.assertFalse(any(mount.get("target") == "/input/assets" for mount in document_init["volumes"]))
        self.assertIn("beta-init-egress", document_init.get("networks") or {})
        initializer = fallback_services["transcription-model-init"]
        self.assertEqual(["python", "-m", "openconnect_transcription.provision_local"], initializer["entrypoint"])
        self.assertIn("--expected-fingerprint", initializer["command"])
        self.assertIn("--expected-model-sha256", initializer["command"])
        self.assertTrue(any(mount.get("target") == "/input/assets" and mount.get("read_only") for mount in initializer["volumes"]))
        self.assertNotIn("beta-init-egress", initializer.get("networks") or {})
        kokoro_init = self.default_config["services"]["kokoro-model-init"]
        self.assertEqual(["python", "-m", "openconnect_kokoro.provision_local"], kokoro_init["entrypoint"])
        self.assertFalse(any(mount.get("target") == "/input/assets" for mount in kokoro_init["volumes"]))
        self.assertIn("beta-init-egress", kokoro_init.get("networks") or {})
        self.assertEqual("sha256:" + self._env_values["CLOUD_LIVEUI_MODEL_SHA256"],
                         self.default_config["services"]["cloud-gateway"]["environment"]["CLOUD_LIVEUI_MODEL_DIGEST"])
        self.assertEqual(self._env_values["CLOUD_LIVEUI_MODEL_SHA256"],
                         self.default_config["services"]["worker-liveui"]["environment"]["MODEL_SHA256"])

        self.assertEqual("false", str(docs_env.get("CLOUD_GATEWAY_ENABLED", "")).lower())
        self.assertEqual("false", str(docs_env.get("DOCS_ASSISTANT_HOST_ENABLED", "")).lower())

    def test_inference_healthcheck_uses_cloud_readiness_and_strips_token_newline(self) -> None:
        health = self.default_config["services"]["worker-inference"]["healthcheck"]["test"][-1]
        context = MagicMock()
        with patch("ssl.create_default_context", return_value=context), \
             patch("pathlib.Path.read_text", return_value="fixture-token\r\n"), \
             patch("urllib.request.urlopen") as request:
            exec(compile(health, "inference healthcheck", "exec"), {})

        sent = request.call_args.args[0]
        self.assertEqual("https://worker-inference:8080/internal/cloud/v1/inference/ready", sent.full_url)
        self.assertEqual("Bearer fixture-token", sent.get_header("Authorization"))
        self.assertIs(context, request.call_args.kwargs["context"])
        self.assertGreater(request.call_args.kwargs["timeout"], 10)
        self.assertGreater(int(self.default_config["services"]["worker-inference"]["healthcheck"]["timeout"].removesuffix("s")),
                           request.call_args.kwargs["timeout"])
        context.load_cert_chain.assert_called_once_with(
            "/run/openconnect-cloud/health-client.crt", "/run/openconnect-cloud/health-client.key"
        )

    def test_gateway_healthcheck_outlives_gateway_probe_deadline(self) -> None:
        timeout = self.default_config["services"]["cloud-gateway"]["healthcheck"]["timeout"]
        match = re.fullmatch(r"(?:(\d+)m)?(\d+)s", timeout)
        self.assertIsNotNone(match, f"Unexpected Compose duration: {timeout}")
        seconds = int(match.group(1) or 0) * 60 + int(match.group(2))
        self.assertGreater(seconds, 60)

    def test_application_healthcheck_allows_cloud_readiness_probe(self) -> None:
        result = subprocess.run(
            ["docker", "compose", "--env-file", str(self._env_file), "-f",
             str(ROOT / "docker-compose-beta-prod.yml"), "config", "--format", "json"],
            cwd=ROOT, env=build_clean_subprocess_env(), capture_output=True, text=True, check=True,
        )
        for config in (self.default_config, json.loads(result.stdout)):
            timeout = config["services"]["application-gateway"]["healthcheck"]["timeout"]
            match = re.fullmatch(r"(?:(\d+)m)?(\d+)s", timeout)
            self.assertIsNotNone(match, f"Unexpected Compose duration: {timeout}")
            self.assertGreater(int(match.group(1) or 0) * 60 + int(match.group(2)), 75)

    def test_health_identity_performs_mutual_tls_with_worker_hostname(self) -> None:
        if not shutil.which("openssl"):
            self.skipTest("OpenSSL is required to generate test certificates")
        worker_dir = Path(self._env_values["CLOUD_INFERENCE_WORKER_SECRETS_DIR"])
        server_context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        server_context.load_cert_chain(worker_dir / "server.crt", worker_dir / "server.key")
        server_context.load_verify_locations(worker_dir / "gateway-client-ca.crt")
        server_context.verify_mode = ssl.CERT_REQUIRED
        client_context = ssl.create_default_context(cafile=worker_dir / "server-ca.crt")
        client_context.load_cert_chain(worker_dir / "health-client.crt", worker_dir / "health-client.key")
        listener = socket.socket()
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(5)
        errors = []

        def serve() -> None:
            try:
                with listener.accept()[0] as connection, server_context.wrap_socket(connection, server_side=True) as secure:
                    secure.sendall(b"ok")
            except Exception as exc:
                errors.append(exc)
            finally:
                listener.close()

        thread = threading.Thread(target=serve)
        thread.start()
        with socket.create_connection(listener.getsockname(), timeout=5) as connection:
            with client_context.wrap_socket(connection, server_hostname="worker-inference") as secure:
                self.assertEqual(b"ok", secure.recv(2))
        thread.join(timeout=5)
        self.assertFalse(thread.is_alive())
        self.assertEqual([], errors)

    def test_database_initialization_precedes_migrations(self) -> None:
        services = self.default_config["services"]
        self.assertEqual("service_healthy", services["database-init"]["depends_on"]["postgres"]["condition"])
        self.assertEqual("service_completed_successfully", services["catalog-init"]["depends_on"]["cloud-migrate"]["condition"])
        self.assertEqual("service_completed_successfully", services["documentation-site"]["depends_on"]["catalog-init"]["condition"])
        for service in ("cloud-migrate", "application-migrate"):
            self.assertEqual("service_completed_successfully", services[service]["depends_on"]["database-init"]["condition"])
        self.assertEqual(self._env_values["POSTGRES_CLOUD_DB"], services["database-init"]["environment"]["POSTGRES_CLOUD_DB"])
        self.assertEqual(self._env_values["POSTGRES_APP_DB"], services["database-init"]["environment"]["POSTGRES_APP_DB"])

    def test_database_bootstrap_validates_names_before_invoking_psql(self) -> None:
        sh = shutil.which("sh")
        git = shutil.which("git")
        if not sh and os.name == "nt" and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            if candidate.is_file():
                sh = str(candidate)
        if not sh or (os.name == "nt" and "system32" in sh.lower()):
            self.skipTest("A local POSIX shell is required")
        env = dict(os.environ, POSTGRES_USER="bootstrap", POSTGRES_PASSWORD="secret-not-for-output",
                   POSTGRES_CLOUD_DB="bad;drop", POSTGRES_APP_DB="app_db")
        invalid = subprocess.run([sh, "scripts/beta/bootstrap.sh", "--mode", "database"],
                                 cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertNotEqual(0, invalid.returncode)
        self.assertIn("invalid database name", invalid.stderr)
        self.assertNotIn(env["POSTGRES_PASSWORD"], invalid.stdout + invalid.stderr)
        env["POSTGRES_CLOUD_DB"] = "app_db"
        same = subprocess.run([sh, "scripts/beta/bootstrap.sh", "--mode", "database"],
                              cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertNotEqual(0, same.returncode)
        self.assertIn("must be distinct", same.stderr)

        bin_dir = self._tmp_path / "mock-psql"
        bin_dir.mkdir(exist_ok=True)
        executable = bin_dir / "psql"
        executable.write_text('#!/bin/sh\nprintf "%s\\n" "$@" > "$OC_TEST_CAPTURE"\ncat >> "$OC_TEST_CAPTURE"\n', encoding="utf-8")
        executable.chmod(0o755)
        capture = self._tmp_path / "database-bootstrap-capture.txt"
        env.update(POSTGRES_CLOUD_DB="cloud_custom", POSTGRES_APP_DB="application_custom",
                   OC_TEST_CAPTURE=capture.as_posix(), PATH=str(bin_dir) + os.pathsep + env.get("PATH", ""))
        result = subprocess.run([sh, "scripts/beta/bootstrap.sh", "--mode", "database"],
                                cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        recorded = capture.read_text(encoding="utf-8")
        self.assertIn("cloud_db=cloud_custom", recorded)
        self.assertIn("app_db=application_custom", recorded)
        self.assertIn("pg_advisory_lock", recorded)
        self.assertIn("format('CREATE DATABASE %I'", recorded)
        self.assertNotIn(env["POSTGRES_PASSWORD"], recorded + result.stdout + result.stderr)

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
        scanner = self.default_config["services"]["clamav"]
        self.assertEqual("none", scanner.get("network_mode"))
        self.assertEqual("100:101", scanner.get("user"))
        self.assertTrue(scanner.get("read_only"))
        self.assertEqual("UTC", scanner["environment"]["TZ"])
        for service in ("worker-security", "worker-document"):
            self.assertEqual("604800", self.default_config["services"][service]["environment"]["OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS"])
        signatures = next(v for v in scanner["volumes"] if v["target"] == "/var/lib/clamav")
        self.assertTrue(signatures["read_only"])
        self.assertEqual("service_completed_successfully", scanner["depends_on"]["clamav-database-init"]["condition"])
        importer = self.default_config["services"]["clamav-database-init"]
        self.assertEqual("none", importer.get("network_mode"))
        self.assertEqual("100:101", importer.get("user"))
        self.assertEqual("service_completed_successfully", importer["depends_on"]["document-volume-init"]["condition"])
        self.assertTrue(next(v for v in importer["volumes"] if v["target"] == "/source")["read_only"])
        for name in ("minio-volume-init", "document-volume-init"):
            self.assertEqual(["CHOWN"], self.default_config["services"][name]["cap_add"])
        minio_data = next(v for v in self.default_config["services"]["minio"]["volumes"] if v["target"] == "/data")
        self.assertTrue(minio_data["volume"]["nocopy"])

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

    def test_catalog_bootstrap_fails_before_mutation_without_published_host(self) -> None:
        sh = shutil.which("sh")
        git = shutil.which("git")
        if not sh and os.name == "nt" and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            if candidate.is_file():
                sh = str(candidate)
        sh = sh or shutil.which("bash")
        if not sh:
            self.skipTest("POSIX sh/bash not found on PATH")
        env = build_clean_subprocess_env()
        env["ConnectionStrings__CloudControlPlane"] = "Host=localhost;Database=openconnect_cloud"
        for mode in ("catalog", "all"):
            result = subprocess.run(
                [sh, "scripts/beta/bootstrap.sh", "--mode", mode],
                cwd=ROOT, env=env, capture_output=True, text=True,
            )
            self.assertNotEqual(0, result.returncode)
            expected = ("published documentation host and dotnet are required" if mode == "catalog"
                        else "Application database connection is required")
            self.assertIn(expected, result.stderr)
            self.assertNotIn("verifying logical databases", result.stdout)

    def test_all_bootstrap_validates_before_running_both_migrations(self) -> None:
        sh = shutil.which("sh")
        git = shutil.which("git")
        if not sh and os.name == "nt" and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            if candidate.is_file():
                sh = str(candidate)
        if not sh:
            self.skipTest("POSIX shell is required")
        bin_dir = self._tmp_path / "mock-bootstrap-tools"
        bin_dir.mkdir(exist_ok=True)
        scripts = {
            "dotnet": '#!/bin/sh\nprintf "dotnet:%s:%s\\n" "$1" "$2" >> "$OC_TEST_CAPTURE"\n[ "${OC_TEST_REJECT:-}" != "$2" ]\n',
            "psql": '#!/bin/sh\nprintf "psql\\n" >> "$OC_TEST_CAPTURE"\ncat >/dev/null\n',
            "nats": '#!/bin/sh\ncase "$*" in *"stream info"*) exit 1;; esac\nexit 0\n',
            "python": '#!/bin/sh\nexit 0\n',
        }
        for name, content in scripts.items():
            executable = bin_dir / name
            executable.write_text(content, encoding="utf-8")
            executable.chmod(0o755)
        docs = self._tmp_path / "docs.dll"
        app = self._tmp_path / "assistant.dll"
        docs.write_text("fixture", encoding="utf-8")
        app.write_text("fixture", encoding="utf-8")
        capture = self._tmp_path / "all-bootstrap-capture.txt"
        env = build_clean_subprocess_env()
        env.update(PATH=str(bin_dir) + os.pathsep + env.get("PATH", ""),
                   OC_TEST_CAPTURE=capture.as_posix(), OC_BETA_DOCS_DLL=docs.as_posix(),
                   OC_BETA_ASSISTANT_DLL=app.as_posix(), OC_BETA_CATALOG_MANIFEST_PATH="fixture",
                   ConnectionStrings__CloudControlPlane="fixture", ConnectionStrings__Default="fixture",
                   POSTGRES_USER="fixture", POSTGRES_PASSWORD="fixture", NATS_URL="nats://fixture",
                   NATS_BOOTSTRAP_USER="fixture", NATS_BOOTSTRAP_PASSWORD="fixture",
                   OC_STORAGE_BOOTSTRAP_ENDPOINT="fixture", OC_STORAGE_BOOTSTRAP_ACCESS_KEY="fixture",
                   OC_STORAGE_BOOTSTRAP_SECRET_KEY="fixture", OC_TEST_REJECT="--validate-beta-all")
        command = [sh, "scripts/beta/bootstrap.sh", "--mode", "all"]
        rejected = subprocess.run(command, cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertNotEqual(0, rejected.returncode)
        self.assertNotIn("psql", capture.read_text(encoding="utf-8"))
        capture.unlink()
        env.pop("OC_TEST_REJECT")
        result = subprocess.run(command, cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        events = capture.read_text(encoding="utf-8").splitlines()
        self.assertEqual([
            f"dotnet:{docs.as_posix()}:--validate-beta-all", "psql",
            f"dotnet:{docs.as_posix()}:--migrate-only",
            f"dotnet:{app.as_posix()}:--migrate-only",
            f"dotnet:{docs.as_posix()}:--validate-beta-catalog",
            f"dotnet:{docs.as_posix()}:--bootstrap-beta-catalog",
        ], events)

    def test_preflight_accepts_application_identity_without_provider_key(self) -> None:
        sh = shutil.which("sh")
        git = shutil.which("git")
        if not sh and os.name == "nt" and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            if candidate.is_file():
                sh = str(candidate)
        if not sh or "system32" in sh.lower() or not shutil.which("openssl"):
            self.skipTest("A POSIX shell with mounted-file and OpenSSL support is required")
        secret_file = Path(self._env_values["OC_BETA_APP_KEY_CERT_DIR"]) / "reasoning-api-key"
        self.assertFalse(secret_file.exists())
        result = subprocess.run([sh, "scripts/beta/preflight.sh", "--env-file", self._env_file.resolve().as_posix()],
                                cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def test_preflight_script_accepts_valid_and_rejects_invalid_without_leaking_secrets(self) -> None:
        sh = shutil.which("sh")
        git = shutil.which("git")
        if not sh and os.name == "nt" and git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            if candidate.is_file():
                sh = str(candidate)
        sh = sh or shutil.which("bash")
        if not sh:
            self.skipTest("POSIX sh/bash not found on PATH")

        def to_shell_path(p: Path) -> str:
            resolved = p.resolve()
            if os.name == "nt" and "system32" in sh.lower():
                drive = resolved.drive.rstrip(":").lower()
                rest = resolved.as_posix().split(":", 1)[1]
                return f"/mnt/{drive}{rest}"
            return resolved.as_posix()

        if not shutil.which("openssl"):
            self.skipTest("OpenSSL is required for mounted certificate checks")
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
        bad_env["OC_KOKORO_CLOUD_CONSUMPTION_ENABLED"] = "false"
        bad_env["OC_BETA_OUTBOX_SUPERVISOR_TENANT"] = "00000000000000000000000000"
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
        self.assertIn("OC_KOKORO_CLOUD_CONSUMPTION_ENABLED", combined)
        self.assertIn("OC_BETA_OUTBOX_SUPERVISOR_TENANT", combined)

        if not extra_flags:
            edge_cert = Path(self._env_values["OC_BETA_EDGE_TLS_DIR"]) / "server.crt"
            original_edge_cert = edge_cert.read_bytes()
            try:
                edge_cert.write_bytes((Path(self._env_values["CLOUD_INFERENCE_WORKER_SECRETS_DIR"]) / "server.crt").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("server certificate does not match OC_BETA_PUBLIC_HOST", result.stderr)
            finally:
                edge_cert.write_bytes(original_edge_cert)

        if not extra_flags:
            fingerprint_file = Path(self._env_values["CLOUD_GATEWAY_SECRETS_DIR"]) / "fingerprint-keys.json"
            original_key = fingerprint_file.read_text(encoding="ascii")
            try:
                fingerprint_file.write_text(original_key * 2, encoding="ascii")
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("fingerprint key file is invalid", result.stderr)
                self.assertNotIn(original_key.strip(), result.stdout + result.stderr)
            finally:
                fingerprint_file.write_text(original_key, encoding="ascii")

        if not extra_flags:
            gateway_dir = Path(self._env_values["CLOUD_GATEWAY_SECRETS_DIR"])
            worker_dir = Path(self._env_values["CLOUD_INFERENCE_WORKER_SECRETS_DIR"])
            sidecar_dir = Path(self._env_values["OC_BETA_WORKER_TLS_DIR"])
            app_worker_dir = Path(self._env_values["OC_BETA_APP_WORKER_TLS_DIR"])
            app_worker_key = app_worker_dir / "client.key"
            original_app_worker_key = app_worker_key.read_bytes()
            app_worker_cert = app_worker_dir / "client.crt"
            original_app_worker_cert = app_worker_cert.read_bytes()
            docs_worker_dir = Path(self._env_values["OC_BETA_DOCS_WORKER_TLS_DIR"])
            try:
                app_worker_cert.write_bytes((docs_worker_dir / "client.crt").read_bytes())
                app_worker_key.write_bytes((docs_worker_dir / "client.key").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("worker clients must use distinct certificate keys", result.stderr)
            finally:
                app_worker_cert.write_bytes(original_app_worker_cert)
                app_worker_key.write_bytes(original_app_worker_key)
            try:
                app_worker_key.write_bytes((worker_dir / "server.key").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("OC_BETA_APP_WORKER_TLS_DIR client certificate and private key do not match", result.stderr)
            finally:
                app_worker_key.write_bytes(original_app_worker_key)

            docs_worker_key = docs_worker_dir / "client.key"
            original_docs_worker_key = docs_worker_key.read_bytes()
            try:
                docs_worker_key.write_bytes((worker_dir / "server.key").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("OC_BETA_DOCS_WORKER_TLS_DIR client certificate and private key do not match", result.stderr)
            finally:
                docs_worker_key.write_bytes(original_docs_worker_key)

            voice_dir = Path(self._env_values["CLOUD_VOICE_WORKER_SECRETS_DIR"])
            authority_ca = voice_dir / "authority-ca.crt"
            original_authority_ca = authority_ca.read_bytes()
            try:
                authority_ca.write_bytes((worker_dir / "server.crt").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("CLOUD_VOICE_WORKER_SECRETS_DIR authority-ca.crt does not trust", result.stderr)
            finally:
                authority_ca.write_bytes(original_authority_ca)

            authority_key = voice_dir / "authority-client.key"
            original_authority_key = authority_key.read_bytes()
            try:
                authority_key.write_bytes((worker_dir / "server.key").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("authority client certificate and private key do not match", result.stderr)
            finally:
                authority_key.write_bytes(original_authority_key)

            sidecar_ca = sidecar_dir / "client-ca.crt"
            original_sidecar_ca = sidecar_ca.read_bytes()
            try:
                sidecar_ca.write_bytes((worker_dir / "server.crt").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("OC_BETA_WORKER_TLS_DIR does not trust the gateway client certificate", result.stderr)
            finally:
                sidecar_ca.write_bytes(original_sidecar_ca)

            gateway_key = gateway_dir / "gateway-client.key"
            original_key = gateway_key.read_bytes()
            try:
                gateway_key.write_bytes((worker_dir / "server.key").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("gateway client certificate and private key do not match", result.stderr)
            finally:
                gateway_key.write_bytes(original_key)

            worker_ca = worker_dir / "gateway-client-ca.crt"
            original_ca = worker_ca.read_bytes()
            try:
                worker_ca.write_bytes((worker_dir / "server.crt").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("does not trust the gateway client certificate", result.stderr)
            finally:
                worker_ca.write_bytes(original_ca)

        if not extra_flags:
            identity_file = Path(self._env_values["OC_BETA_APP_KEY_CERT_DIR"]) / "identity-signing-key"
            original = identity_file.read_text(encoding="utf-8")
            try:
                for secret in ("short", self._env_values["OPENCONNECT_WORKER_SIGNING_KEY"]):
                    identity_file.write_text(secret, encoding="utf-8")
                    result = subprocess.run(
                        [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                        cwd=ROOT, capture_output=True, text=True,
                    )
                    self.assertNotEqual(0, result.returncode)
                    self.assertNotIn(secret, result.stdout + result.stderr)
                identity_file.unlink()
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("identity-signing-key", result.stderr)
            finally:
                identity_file.write_text(original, encoding="utf-8")

        if not extra_flags:
            worker_token_file = Path(self._env_values["CLOUD_LIVEUI_WORKER_SECRETS_DIR"]) / "worker-token"
            original_worker_token = worker_token_file.read_text(encoding="utf-8")
            try:
                worker_token_file.write_text("different-worker-token", encoding="utf-8")
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("liveui-worker-token must match", result.stderr)
                self.assertNotIn(original_worker_token, result.stdout + result.stderr)
            finally:
                worker_token_file.write_text(original_worker_token, encoding="utf-8")

        if not extra_flags:
            worker_dir = Path(self._env_values["CLOUD_INFERENCE_WORKER_SECRETS_DIR"])
            client_cert = worker_dir / "health-client.crt"
            original_cert = client_cert.read_bytes()
            try:
                client_cert.write_bytes((Path(self._env_values["CLOUD_LIVEUI_WORKER_SECRETS_DIR"]) / "server.crt").read_bytes())
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("health client certificate is not trusted", result.stderr)
            finally:
                client_cert.write_bytes(original_cert)

        if not extra_flags:
            token_file = Path(self._env_values["CLOUD_GATEWAY_SECRETS_DIR"]) / "transcription-worker-token"
            original_token = token_file.read_text(encoding="utf-8")
            try:
                token_file.write_text("mismatched-token", encoding="utf-8")
                result = subprocess.run(
                    [sh, preflight, "--env-file", to_shell_path(self._env_file)],
                    cwd=ROOT, capture_output=True, text=True,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("transcription-worker-token must match", result.stderr)
                self.assertNotIn(original_token, result.stdout + result.stderr)
            finally:
                token_file.write_text(original_token, encoding="utf-8")

        for key, value, expected in (
            ("CLOUD_INFERENCE_WORKER_CERT_SHA256", self._env_values["CLOUD_GATEWAY_TRUST_CERT_SHA256"].upper(), "distinct"),
            ("CLOUD_LIVEUI_WORKER_CERT_SHA256", self._env_values["CLOUD_INFERENCE_WORKER_CERT_SHA256"], "distinct"),
            ("CLOUD_VOICE_WORKER_CERT_SHA256", "sha256:" + "5" * 64, "fingerprint"),
            ("CLOUD_VOICE_WORKER_CERT_SHA256", "66" * 32, "does not match" if not extra_flags else ""),
            ("CLOUD_HOST_PRIVACY_CERT_SHA256", "77" * 32, "does not match" if not extra_flags else ""),
            ("CLOUD_HOST_PRIVACY_PFX_PASSWORD", "incorrect-but-long-password", "does not match" if not extra_flags else ""),
            ("CLOUD_VOICE_DEPLOYMENT_ID", "beta-voice-01", "deployment GUID"),
            ("CLOUD_LIVEUI_DEPLOYMENT_ID", "00000000-0000-0000-0000-000000000000", "deployment GUID"),
            ("CLOUD_INFERENCE_DEPLOYMENT_ID", self._env_values["CLOUD_VOICE_DEPLOYMENT_ID"], "distinct"),
            ("POSTGRES_CLOUD_DB", "bad-name", "PostgreSQL identifiers"),
            ("POSTGRES_CLOUD_DB", "openconnect_app", "distinct"),
            ("CLOUD_LIVEUI_METERED_ENABLED", "false", "enabled"),
            ("CLOUD_LIVEUI_METERED_ENABLED", "1", "enabled"),
            ("CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS", "8193", "between"),
            ("CLOUD_INFERENCE_MODEL_THREADS", "17", "between"),
            ("CLOUD_LIVEUI_MODEL_CONTEXT_TOKENS", "255", "between"),
            ("CLOUD_INFERENCE_MODEL_FORMAT", "gguf", "chatml"),
            ("CLOUD_INFERENCE_MODEL_PATH", "/models/other.gguf", "shared"),
            ("CLOUD_INFERENCE_TOKENIZER_ENABLED", "false", "enabled"),
            ("OC_BETA_TRANSCRIPTION_BACKEND", "faster-whisper", "local-model"),
            ("OC_TRANSCRIPTION_MODEL_REVISION", "latest", "immutable"),
            ("OC_TRANSCRIPTION_MODEL_FINGERPRINT", "sha256:" + "a" * 64, "unprefixed"),
            ("TRANSCRIPTION_MAX_AUDIO_BYTES", "5242880", "5760044"),
            ("TRANSCRIPTION_MAX_DURATION_MS", "60000", "120000"),
            ("CLOUD_LIVEUI_MODEL_REVISION", "invalid", "commit hash"),
            ("CLOUD_LIVEUI_MODEL_SHA256", "sha256:" + "a" * 64, "unprefixed"),
            ("CLOUD_INFERENCE_MODEL_DIGEST", "a" * 64, "canonical"),
            ("OC_KOKORO_MODEL_DIGEST", "A" * 64, "canonical"),
            ("CLOUD_INFERENCE_MODEL_DIGEST", "sha256:" + "0" * 64, "all-zero"),
        ):
            if not expected:
                continue
            invalid = dict(self._env_values)
            invalid[key] = value
            write_env_file(bad_file, invalid)
            # Certificate and PFX mismatch cases need file checks; the remaining
            # cases validate environment parsing independently of mounted files.
            case_flags = extra_flags if expected == "does not match" else ["--skip-file-checks"]
            result = subprocess.run(
                [sh, preflight, "--env-file", to_shell_path(bad_file), *case_flags],
                cwd=ROOT, capture_output=True, text=True,
            )
            self.assertNotEqual(0, result.returncode, key)
            self.assertIn(expected, result.stderr)
            self.assertNotIn(self._env_values["POSTGRES_PASSWORD"], result.stdout + result.stderr)


@unittest.skipUnless(shutil.which("sh") and shutil.which("openssl"),
                     "Beta preflight requires a POSIX shell and OpenSSL")
class BetaMetaPreflightTests(unittest.TestCase):
    def test_example_meta_model_passes_full_preflight_with_pinned_contract(self) -> None:
        fixture = tempfile.TemporaryDirectory(prefix="oc-meta-preflight-test-")
        self.addCleanup(fixture.cleanup)
        tmp_path = Path(fixture.name)
        example = dict(
            line.split("=", 1)
            for line in ENV_EXAMPLE_FILE.read_text(encoding="utf-8").splitlines()
            if line and not line.startswith("#") and "=" in line
        )
        values = build_valid_sanitized_env(tmp_path)
        contract = tmp_path / "meta-contract.json"
        key = tmp_path / "meta-api-key"
        token = tmp_path / "meta-proxy-token"
        contract.write_text(json.dumps({
            "schemaVersion": "openconnect.cloud.meta-contract/v1",
            "provider": "meta-model-api",
            "origin": "https://api.meta.ai/v1",
            "modelId": "muse-spark-1.3",
            "modelRevision": "fixture-revision",
            "contextWindow": 1048576,
        }), encoding="utf-8")
        key.write_bytes(b"synthetic-distinct-api-key")
        token.write_bytes(b"x" * 32)
        for name in ("CLOUD_INFERENCE_PROVIDER", "CLOUD_INFERENCE_CONTRACT_VERSION", "CLOUD_INFERENCE_MODEL_ID"):
            values[name] = example[name]
        values.update(
            CLOUD_INFERENCE_MODEL_REVISION="fixture-revision",
            CLOUD_INFERENCE_MODEL_DIGEST="sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest(),
            OC_BETA_META_CONTRACT_FILE=str(contract),
            OC_BETA_META_API_KEY_FILE=str(key),
            OC_BETA_META_PROXY_TOKEN_FILE=str(token),
        )
        env_file = tmp_path / "beta.env"
        write_env_file(env_file, values)
        command = ["sh", "scripts/beta/preflight.sh", "--env-file", str(env_file)]
        result = subprocess.run([*command, "--meta-overlay"], cwd=ROOT, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

        result = subprocess.run(command, cwd=ROOT, capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("CLOUD_INFERENCE_PROVIDER and --meta-overlay", result.stderr)

        token.unlink()
        result = subprocess.run([*command, "--meta-overlay"], cwd=ROOT, capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Meta provider contract or secret files are invalid", result.stderr)


if __name__ == "__main__":
    unittest.main()
