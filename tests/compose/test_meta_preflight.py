import hashlib
import importlib.util
import json
import subprocess
import sys
from pathlib import Path

import pytest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts/beta/validate_meta_inputs.py"
spec = importlib.util.spec_from_file_location("validate_meta_inputs", SCRIPT)
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)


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
