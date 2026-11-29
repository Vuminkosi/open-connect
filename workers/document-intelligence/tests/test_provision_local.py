import hashlib
import io
from pathlib import Path

import pytest

from openconnect_document_intelligence.app import ServiceConfig
import openconnect_document_intelligence.provision_local as importer
from openconnect_document_intelligence.provision_local import provision
from openconnect_worker_common.models.runtime_cache import RuntimeModelCacheManager


def test_download_retries_and_reuses_verified_cache(tmp_path, monkeypatch):
    config_file = Path(__file__).resolve().parents[1] / "config" / "beta.json"
    config = ServiceConfig.model_validate_json(config_file.read_bytes())
    content = b"test-traineddata"
    digest = hashlib.sha256(content).hexdigest()
    asset = config.manifest.assets[0].model_copy(update={"sha256": digest, "sizeBytes": len(content)})
    config = config.model_copy(update={"manifest": config.manifest.model_copy(update={"assets": [asset]})})
    local_config = tmp_path / "serve.json"
    local_config.write_text(config.model_dump_json(), encoding="utf-8")
    calls = []

    class Opener:
        def open(self, request, timeout):
            calls.append(request.full_url)
            if len(calls) == 1:
                raise OSError("interrupted")
            return io.BytesIO(content)

    monkeypatch.setattr(importer.urllib.request, "build_opener", lambda *args: Opener())
    monkeypatch.setattr(importer.time, "sleep", lambda _: None)
    cache = tmp_path / "cache"
    importer.download(local_config, cache, config.manifest.immutableRevision, digest)
    importer.download(local_config, cache, config.manifest.immutableRevision, digest)
    assert len(calls) == 2
    assert all(config.manifest.immutableRevision in url for url in calls)
    assert RuntimeModelCacheManager(cache, "document-intelligence").verify_for_request(
        config.manifest, license_accepted=True, commercial_use=True).ready


def test_download_rejects_unapproved_model_before_network(tmp_path, monkeypatch):
    config_file = Path(__file__).resolve().parents[1] / "config" / "beta.json"
    config = ServiceConfig.model_validate_json(config_file.read_bytes())
    config = config.model_copy(update={"manifest": config.manifest.model_copy(update={"modelId": "other/model"})})
    local_config = tmp_path / "serve.json"
    local_config.write_text(config.model_dump_json(), encoding="utf-8")
    monkeypatch.setattr(importer.urllib.request, "build_opener",
                        lambda *args: pytest.fail("network must not be opened"))
    with pytest.raises(ValueError, match="upstream identity"):
        importer.download(local_config, tmp_path / "cache", config.manifest.immutableRevision,
                          config.manifest.assets[0].sha256)


def test_offline_import_binds_serving_manifest_and_preserves_verified_revision(tmp_path):
    config_file = Path(__file__).resolve().parents[1] / "config" / "beta.json"
    config = ServiceConfig.model_validate_json(config_file.read_bytes())
    source = tmp_path / "source"
    source.mkdir()
    content = b"synthetic traineddata"
    (source / "eng.traineddata").write_bytes(content)
    digest = hashlib.sha256(content).hexdigest()
    asset = config.manifest.assets[0].model_copy(update={"relativePath": "eng.traineddata", "sha256": digest,
                                                        "sizeBytes": len(content)})
    manifest = config.manifest.model_copy(update={"assets": [asset]})
    config = config.model_copy(update={"manifest": manifest})
    local_config = tmp_path / "serve.json"
    local_config.write_text(config.model_dump_json(), encoding="utf-8")
    cache = tmp_path / "cache"
    with pytest.raises(ValueError, match="identity"):
        provision(source, local_config, cache, "wrong", digest)
    with pytest.raises(ValueError, match="identity"):
        provision(source, local_config, cache, manifest.immutableRevision, "0" * 64)
    assert not cache.exists()
    provision(source, local_config, cache, manifest.immutableRevision, "sha256:" + digest)
    assert RuntimeModelCacheManager(cache, "document-intelligence").verify_for_request(
        manifest, license_accepted=config.licenseAccepted, commercial_use=config.commercialUse).ready
    (source / "eng.traineddata").write_bytes(b"tampered")
    changed = manifest.model_copy(update={"immutableRevision": "other"})
    local_config.write_text(config.model_copy(update={"manifest": changed}).model_dump_json(), encoding="utf-8")
    with pytest.raises(ValueError, match="verification"):
        provision(source, local_config, cache, "other", digest)
    assert RuntimeModelCacheManager(cache, "document-intelligence").verify_for_request(
        manifest, license_accepted=config.licenseAccepted, commercial_use=config.commercialUse).ready
