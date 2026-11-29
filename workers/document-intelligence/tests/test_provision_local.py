import hashlib
from pathlib import Path

import pytest

from openconnect_document_intelligence.app import ServiceConfig
from openconnect_document_intelligence.provision_local import provision
from openconnect_worker_common.models.runtime_cache import RuntimeModelCacheManager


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
