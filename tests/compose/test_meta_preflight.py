import hashlib
import importlib.util
import json
import shutil
import subprocess
import sys
from pathlib import Path

import pytest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts/beta/validate_meta_inputs.py"
spec = importlib.util.spec_from_file_location("validate_meta_inputs", SCRIPT)
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)

PREFLIGHT = Path(__file__).resolve().parents[2] / "scripts/beta/preflight.sh"

CANONICAL_IMAGE_DIGESTS = {
    "OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST": "sha256:" + "1a2b3c4d" * 8,
    "OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST": "sha256:" + "5e6f7a8b" * 8,
    "OC_BETA_RELEASE_VOICE_IMAGE_DIGEST": "sha256:" + "9c0d1e2f" * 8,
}

BASE_ENV = {
    "OC_BETA_PUBLIC_HOST": "beta.example.com",
    "OC_BETA_IMAGE_TAG": "local",
    "CLOUD_OIDC_AUTHORITY": "https://login.example.com/beta",
    "CLOUD_OIDC_CLIENT_ID": "openconnect-beta-client",
    "CLOUD_OIDC_CLIENT_SECRET": "oidc-client-secret-sentinel",
    "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED": "true",
    "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED": "true",
    "OpenConnect__Meta__ApiKey": "meta-api-key-sentinel",
    **CANONICAL_IMAGE_DIGESTS,
}


def _write_env(path: Path, values: dict) -> Path:
    lines = [f"{key}={value}" for key, value in values.items() if value is not None]
    path.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    return path


def _shell() -> str | None:
    sh = shutil.which("sh")
    if not sh:
        git = shutil.which("git")
        if git:
            candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
            if candidate.is_file():
                sh = str(candidate)
    return sh


def _run_preflight(env_file: Path, *args: str):
    sh = _shell()
    if not sh:
        pytest.skip("A local POSIX shell is required")
    return subprocess.run(
        [sh, str(PREFLIGHT), "--env-file", str(env_file), *args],
        capture_output=True,
        text=True,
        timeout=30,
    )


def test_meta_inputs_accept_exact_contract_and_reject_tampering(tmp_path):
    contract = tmp_path / "contract.json"
    key = tmp_path / "key"
    token = tmp_path / "token"
    data = {"schemaVersion": "openconnect.cloud.meta-contract/v1", "provider": "meta-model-api",
            "origin": "https://api.meta.ai/v1", "modelId": "muse-spark-1.3",
            "modelRevision": "revision-1", "contextWindow": 1048576}
    contract.write_text(json.dumps(data), encoding="utf-8")
    key.write_bytes(b"example-valid-secret\n")
    token.write_bytes(b"x" * 32 + b"\n")
    digest = "sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest()
    args = [str(contract), str(key), str(token), "revision-1", digest]
    validator.validate(*args)
    with pytest.raises(ValueError):
        validator.validate(*args[:-1], "sha256:" + "0" * 64)
    token.write_bytes(b"short")
    with pytest.raises(ValueError):
        validator.validate(*args)
    token.write_bytes(b"x" * 32)
    data["origin"] = "https://example.com/v1"
    contract.write_text(json.dumps(data), encoding="utf-8")
    args[-1] = "sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest()
    with pytest.raises(ValueError):
        validator.validate(*args)


def test_meta_contract_rejects_duplicate_keys(tmp_path):
    contract = tmp_path / "contract.json"
    contract.write_bytes(b'{"provider":"one","provider":"two"}')
    digest = "sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest()
    with pytest.raises(ValueError):
        validator.validate(str(contract), str(tmp_path / "key"), str(tmp_path / "token"), "rev", digest)


def test_meta_contributor_contract_must_match_approved_model(tmp_path):
    contract = tmp_path / "contract.json"
    key = tmp_path / "key"
    token = tmp_path / "token"
    contract.write_text(json.dumps({"schemaVersion": "openconnect.cloud.meta-contract/v1",
                                   "provider": "meta-model-api", "origin": "https://api.meta.ai/v1",
                                   "modelId": "muse-spark-1.3-contributor", "modelRevision": "rev",
                                   "contextWindow": 1048576}), encoding="utf-8")
    key.write_bytes(b"example-valid-secret")
    token.write_bytes(b"x" * 32)
    digest = "sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest()
    args = [str(contract), str(key), str(token), "rev", digest]
    validator.validate(*args, "muse-spark-1.3-contributor")
    result = subprocess.run([sys.executable, str(SCRIPT), *args, "muse-spark-1.3-contributor"],
                            capture_output=True, text=True)
    assert result.returncode == 0
    assert "example-valid-secret" not in result.stdout + result.stderr
    with pytest.raises(ValueError):
        validator.validate(*args, "muse-spark-1.3")
    with pytest.raises(ValueError):
        validator.validate(*args, "unapproved-provider-model")


def test_invalid_secret_is_not_reported(tmp_path):
    contract = tmp_path / "contract.json"
    key = tmp_path / "key"
    token = tmp_path / "token"
    contract.write_text(json.dumps({"schemaVersion": "openconnect.cloud.meta-contract/v1",
                                   "provider": "meta-model-api", "origin": "https://api.meta.ai/v1",
                                   "modelId": "muse-spark-1.3", "modelRevision": "rev",
                                   "contextWindow": 1048576}), encoding="utf-8")
    key.write_bytes(b"private placeholder value")
    token.write_bytes(b"x" * 32)
    digest = "sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest()
    result = subprocess.run([sys.executable, str(SCRIPT), str(contract), str(key), str(token), "rev", digest],
                            capture_output=True, text=True)
    assert result.returncode != 0
    assert "private placeholder value" not in result.stdout + result.stderr


def _without_meta_api_key() -> dict:
    return {key: value for key, value in BASE_ENV.items() if key != "OpenConnect__Meta__ApiKey"}


def test_preflight_accepts_inline_meta_api_key(tmp_path):
    env_file = _write_env(tmp_path / "environment", BASE_ENV)
    result = _run_preflight(env_file)
    assert result.returncode == 0, result.stdout + result.stderr
    assert "preflight: OK" in result.stdout
    assert BASE_ENV["OpenConnect__Meta__ApiKey"] not in result.stdout + result.stderr


def test_preflight_rejects_removed_meta_api_key_file_source(tmp_path):
    key_file = tmp_path / "meta-key"
    key_file.write_text("meta-api-key-from-file-sentinel\n", encoding="utf-8")
    for values in (dict(BASE_ENV, OC_BETA_META_API_KEY_FILE=str(key_file)),
                   dict(_without_meta_api_key(), OC_BETA_META_API_KEY_FILE=str(key_file))):
        result = _run_preflight(_write_env(tmp_path / "environment", values))
        assert result.returncode == 1, result.stdout + result.stderr
        assert "OC_BETA_META_API_KEY_FILE is no longer supported; set OpenConnect__Meta__ApiKey directly" in result.stderr
        combined = result.stdout + result.stderr
        assert str(key_file) not in combined
        assert "meta-api-key-from-file-sentinel" not in combined
        assert BASE_ENV["OpenConnect__Meta__ApiKey"] not in combined


def test_preflight_requires_primary_meta_api_key(tmp_path):
    result = _run_preflight(_write_env(tmp_path / "environment", _without_meta_api_key()))
    assert result.returncode == 1, result.stdout + result.stderr
    assert "OpenConnect__Meta__ApiKey must be set and non-empty" in result.stderr


def test_preflight_rejects_legacy_meta_api_key_names(tmp_path):
    for name in ("OpenConnect__MetaApiKey", "OpenConnect__ApiKey"):
        values = dict(_without_meta_api_key(), **{name: "legacy-meta-api-key-sentinel"})
        result = _run_preflight(_write_env(tmp_path / "environment", values))
        assert result.returncode == 1, (name, result.stdout + result.stderr)
        assert "OpenConnect__Meta__ApiKey must be set and non-empty" in result.stderr, (name, result.stderr)
        assert "legacy-meta-api-key-sentinel" not in result.stdout + result.stderr, name


def test_preflight_rejects_placeholder_inline_meta_api_key(tmp_path):
    values = dict(BASE_ENV, OpenConnect__Meta__ApiKey="changeme-meta-api-key")
    result = _run_preflight(_write_env(tmp_path / "environment", values))
    assert result.returncode == 1, result.stdout + result.stderr
    assert "OpenConnect__Meta__ApiKey contains a forbidden placeholder or development value" in result.stderr
    assert "changeme-meta-api-key" not in result.stdout + result.stderr


def test_preflight_rejects_non_printable_inline_meta_api_key(tmp_path):
    values = dict(BASE_ENV, OpenConnect__Meta__ApiKey="meta\tkey-sentinel")
    result = _run_preflight(_write_env(tmp_path / "environment", values))
    assert result.returncode == 1, result.stdout + result.stderr
    assert "OpenConnect__Meta__ApiKey must be a printable ASCII API key of 1 to 4096 characters" in result.stderr
    assert "meta\tkey-sentinel" not in result.stdout + result.stderr


def test_meta_credentials_are_sufficient_without_an_overlay_selection(tmp_path):
    # Meta-first is the default topology: the credential source alone configures it.
    assert "CLOUD_INFERENCE_PROVIDER" not in BASE_ENV
    env_file = _write_env(tmp_path / "environment", BASE_ENV)
    result = _run_preflight(env_file)
    assert result.returncode == 0, result.stdout + result.stderr
    assert "preflight: OK" in result.stdout
