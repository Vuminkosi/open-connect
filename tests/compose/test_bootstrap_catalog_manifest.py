import json
from pathlib import Path
import sys
import uuid

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_catalog_manifest as catalog


@pytest.fixture
def bindings():
    return {key: str(uuid.uuid4()) for key in catalog.ID_KEYS}


@pytest.fixture
def environment():
    values = {
        "OC_BETA_REGION": "eu",
        "CLOUD_INFERENCE_MODEL_ID": "muse-spark-1.3-contributor",
        "CLOUD_INFERENCE_CONTRACT_VERSION": "meta-contract-v1",
        "CLOUD_LIVEUI_CONTRACT_VERSION": "liveui-v1",
        "CLOUD_LIVEUI_MODEL_ID": "example/model",
        "CLOUD_VOICE_CONTRACT_VERSION": "voice-v1",
        "OC_KOKORO_MODEL": "hexgrad/Kokoro-82M",
    }
    for name in ("INFERENCE", "LIVEUI", "VOICE"):
        values[f"CLOUD_{name}_ENDPOINT_REFERENCE"] = name.lower()
        values[f"OC_BETA_RELEASE_{name}_IMAGE_DIGEST"] = "sha256:" + "a" * 64
    for prefix in ("CLOUD_INFERENCE_MODEL", "CLOUD_LIVEUI_MODEL", "OC_KOKORO_MODEL"):
        values[f"{prefix}_REVISION"] = "revision-1"
        values[f"{prefix}_DIGEST"] = "sha256:" + "b" * 64
    return values


def test_manifest_uses_bindings_and_release_digests(environment, bindings):
    entries = json.loads(catalog.build(environment, bindings))
    assert [entry["capabilityId"] for entry in entries] == ["inference.chat", "inference.liveui", "voice.synthesize"]
    assert [entry["id"] for entry in entries] == list(bindings.values())
    assert all(entry["imageDigest"] == "sha256:" + "a" * 64 for entry in entries)
    assert all(entry["transport"] == "https-mtls" for entry in entries)


@pytest.mark.parametrize("name,value", [
    ("OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST", ""),
    ("OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST", "sha256:" + "0" * 64),
    ("CLOUD_INFERENCE_CONTRACT_VERSION", "other"),
    ("OC_BETA_VOICE_CONCURRENCY", "17"),
    ("CLOUD_VOICE_ENDPOINT_REFERENCE", "inference"),
])
def test_invalid_release_and_configuration_fail_closed(environment, bindings, name, value):
    environment[name] = value
    with pytest.raises(ValueError, match="catalog_configuration_invalid"):
        catalog.build(environment, bindings)


def test_duplicate_bindings_are_rejected(environment, bindings):
    bindings[catalog.ID_KEYS[1]] = bindings[catalog.ID_KEYS[0]]
    with pytest.raises(ValueError, match="catalog_bindings_invalid"):
        catalog.build(environment, bindings)


def test_output_size_is_bounded(tmp_path):
    with pytest.raises(ValueError, match="catalog_output_invalid"):
        catalog.publish(tmp_path, b"x" * 32769)
