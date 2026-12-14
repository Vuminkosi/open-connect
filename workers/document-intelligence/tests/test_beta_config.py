"""Validation tests for the production beta document-intelligence configuration."""

from __future__ import annotations

from pathlib import Path

from openconnect_document_intelligence.app import ServiceConfig
from openconnect_worker_common.models.resource_admission import AdmissionVerdict, admit

CONFIG_DIR = Path(__file__).resolve().parents[1] / "config"


def test_beta_config_validates_strict_schema_and_resource_admission() -> None:
    beta_path = CONFIG_DIR / "beta.json"
    assert beta_path.is_file(), f"Missing beta config: {beta_path}"

    config = ServiceConfig.model_validate_json(beta_path.read_bytes())
    assert config.manifest.workerKind == "document-intelligence"
    assert config.manifest.immutableRevision not in ("", "main", "latest")
    assert len(config.manifest.assets) >= 1
    for asset in config.manifest.assets:
        assert asset.sizeBytes > 0
        assert len(asset.sha256) == 64
        assert asset.sha256 != "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"

    assert config.resourceRequest.memoryMb > 0
    assert config.resourceRequest.cpuMillicores > 0
    assert config.resourceRequest.gpuRequired is False
    assert config.resourceRequest.vramMb == 0
    assert admit(config.resourceRequest, config.resourceBudget).verdict == AdmissionVerdict.ADMIT
    assert config.tesseractPath.startswith("/")
    assert config.clamSocket.startswith("/")
    assert config.licenseAccepted is True
