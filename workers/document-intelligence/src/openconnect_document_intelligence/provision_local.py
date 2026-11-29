"""Import approved local OCR assets using the document worker's serving manifest."""

from __future__ import annotations

import argparse
import shutil
from pathlib import Path

from openconnect_document_intelligence.app import ServiceConfig
from openconnect_worker_common.models.resource_admission import AdmissionVerdict, admit
from openconnect_worker_common.models.runtime_cache import RuntimeModelCacheManager


def provision(source: Path, config_file: Path, cache: Path, revision: str, digest: str) -> None:
    source = source.resolve(strict=True)
    if not source.is_dir() or config_file.stat().st_size > 1_048_576:
        raise ValueError("invalid model source or configuration")
    config = ServiceConfig.model_validate_json(config_file.read_bytes())
    manifest = config.manifest
    assets = [asset for asset in manifest.assets if asset.relativePath == "eng.traineddata"]
    expected = digest.removeprefix("sha256:").lower()
    request = config.resourceRequest
    if (manifest.workerKind != "document-intelligence" or manifest.immutableRevision != revision or
            len(assets) != 1 or assets[0].sha256.lower() != expected or
            request.memoryMb <= 0 or request.cpuMillicores <= 0 or request.gpuRequired or request.vramMb > 0 or
            admit(request, config.resourceBudget).verdict != AdmissionVerdict.ADMIT):
        raise ValueError("OCR model identity or resource admission failed")

    def copy_asset(asset, target: Path) -> None:
        original = (source / asset.relativePath).resolve(strict=True)
        if not original.is_relative_to(source) or not original.is_file():
            raise ValueError("model asset is outside the source directory")
        with original.open("rb") as reader, target.open("xb") as writer:
            shutil.copyfileobj(reader, writer, length=1024 * 1024)

    result = RuntimeModelCacheManager(cache, "document-intelligence").provision_or_verify(
        manifest, license_accepted=config.licenseAccepted, commercial_use=config.commercialUse,
        asset_fetcher=copy_asset,
    )
    if not result.ready:
        raise ValueError(f"OCR model verification failed: {result.reason}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Import verified local OCR assets.")
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--cache", type=Path, required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--digest", required=True)
    args = parser.parse_args()
    provision(args.source, args.config, args.cache, args.revision, args.digest)
    print("Verified OCR assets imported.")


if __name__ == "__main__":
    main()
