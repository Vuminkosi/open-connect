import hashlib
import json

import pytest

import openconnect_security.provision_local as importer
from openconnect_security.runtime_cache import RuntimeModelCacheManager, RuntimeModelManifest


def test_disabled_models_do_not_read_or_create_anything(tmp_path):
    source = tmp_path / "absent"
    cache = tmp_path / "cache"
    importer.provision(source, cache, [], license_accepted=False)
    assert not source.exists()
    assert not cache.exists()


def test_enabled_model_uses_local_bundle_and_verifies_artifacts(tmp_path, monkeypatch):
    monkeypatch.setattr(importer.importlib.util, "find_spec", lambda _: object())
    source = tmp_path / "source"
    assets = source / "gliner-pii"
    assets.mkdir(parents=True)
    content = b"fixture model"
    (assets / "weights.bin").write_bytes(content)
    manifest = {"workerKind": "security", "modelId": "fixture/model", "immutableRevision": "a" * 40,
                "license": "mit", "assets": [{"relativePath": "weights.bin",
                "sha256": hashlib.sha256(content).hexdigest(), "sizeBytes": len(content)}]}
    (source / "manifests.json").write_text(json.dumps({"gliner-pii": manifest}), encoding="utf-8")
    cache = tmp_path / "cache"
    importer.provision(source, cache, ["gliner-pii"], license_accepted=True)
    parsed = RuntimeModelManifest.model_validate(manifest)
    assert RuntimeModelCacheManager(cache, "security").verify_for_request(parsed, license_accepted=True).ready
    (assets / "weights.bin").write_bytes(b"corrupt")
    manifest["immutableRevision"] = "b" * 40
    (source / "manifests.json").write_text(json.dumps({"gliner-pii": manifest}), encoding="utf-8")
    with pytest.raises(ValueError, match="verification"):
        importer.provision(source, cache, ["gliner-pii"], license_accepted=True)
    assert RuntimeModelCacheManager(cache, "security").verify_for_request(parsed, license_accepted=True).ready


def test_missing_runtime_and_unsupported_detector_fail_closed(tmp_path, monkeypatch):
    monkeypatch.setattr(importer.importlib.util, "find_spec", lambda _: None)
    with pytest.raises(ValueError, match="runtime dependency"):
        importer.provision(tmp_path, tmp_path / "cache", ["gliner-pii"], license_accepted=True)
    with pytest.raises(ValueError, match="unsupported"):
        importer.provision(tmp_path, tmp_path / "cache", ["qwen3guard"], license_accepted=True)
