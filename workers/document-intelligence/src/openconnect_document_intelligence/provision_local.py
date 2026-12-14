"""Import approved local OCR assets using the document worker's serving manifest."""

from __future__ import annotations

import argparse
import hashlib
import re
import shutil
import time
import urllib.request
from pathlib import Path

from openconnect_document_intelligence.app import ServiceConfig
from openconnect_worker_common.models.resource_admission import AdmissionVerdict, admit
from openconnect_worker_common.models.runtime_cache import RuntimeModelCacheManager


def _configuration(config_file: Path, revision: str, digest: str) -> ServiceConfig:
    if config_file.stat().st_size > 1_048_576:
        raise ValueError("invalid model configuration")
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
    return config


def _provision(config: ServiceConfig, cache: Path, fetcher) -> None:
    result = RuntimeModelCacheManager(cache, "document-intelligence").provision_or_verify(
        config.manifest, license_accepted=config.licenseAccepted, commercial_use=config.commercialUse,
        asset_fetcher=fetcher,
    )
    if not result.ready:
        raise ValueError(f"OCR model verification failed: {result.reason}")


def provision(source: Path, config_file: Path, cache: Path, revision: str, digest: str) -> None:
    source = source.resolve(strict=True)
    if not source.is_dir():
        raise ValueError("invalid model source")
    config = _configuration(config_file, revision, digest)

    def copy_asset(asset, target: Path) -> None:
        original = (source / asset.relativePath).resolve(strict=True)
        if not original.is_relative_to(source) or not original.is_file():
            raise ValueError("model asset is outside the source directory")
        with original.open("rb") as reader, target.open("xb") as writer:
            shutil.copyfileobj(reader, writer, length=1024 * 1024)

    _provision(config, cache, copy_asset)


class _RejectRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("OCR download redirect is not permitted")


def download(config_file: Path, cache: Path, revision: str, digest: str) -> None:
    config = _configuration(config_file, revision, digest)
    if config.manifest.modelId != "tesseract-ocr/tessdata_fast" or not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("OCR upstream identity is invalid")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), _RejectRedirect())

    def fetch_asset(asset, target: Path) -> None:
        if asset.relativePath != "eng.traineddata" or not 1 <= asset.sizeBytes <= 32 * 1024 * 1024:
            raise ValueError("OCR artifact is invalid")
        url = f"https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/{revision}/eng.traineddata"
        last_error = None
        for attempt in range(3):
            created = False
            try:
                digest_state = hashlib.sha256()
                size = 0
                with opener.open(urllib.request.Request(url), timeout=30) as response:
                    with target.open("xb") as writer:
                        created = True
                        while chunk := response.read(1024 * 1024):
                            size += len(chunk)
                            if size > asset.sizeBytes:
                                raise ValueError("OCR artifact exceeds expected size")
                            digest_state.update(chunk)
                            writer.write(chunk)
                if size != asset.sizeBytes or digest_state.hexdigest() != asset.sha256.lower():
                    raise ValueError("OCR artifact digest mismatch")
                return
            except (OSError, ValueError) as exc:
                last_error = exc
                if created:
                    target.unlink(missing_ok=True)
                if attempt < 2:
                    time.sleep(2 ** attempt)
        raise ValueError("OCR download or verification failed") from last_error

    _provision(config, cache, fetch_asset)


def main() -> None:
    parser = argparse.ArgumentParser(description="Import verified local OCR assets.")
    parser.add_argument("--source", type=Path)
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--cache", type=Path, required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--digest", required=True)
    parser.add_argument("--mode", choices=("operator-import", "first-start-if-missing", "verify-existing-only"), default="operator-import")
    args = parser.parse_args()
    if args.mode == "operator-import":
        if args.source is None:
            parser.error("--source is required for operator-import")
        provision(args.source, args.config, args.cache, args.revision, args.digest)
    elif args.mode == "verify-existing-only":
        config = _configuration(args.config, args.revision, args.digest)
        result = RuntimeModelCacheManager(args.cache, "document-intelligence").verify_for_request(
            config.manifest, license_accepted=config.licenseAccepted, commercial_use=config.commercialUse)
        if not result.ready:
            raise ValueError("OCR model verification failed")
    else:
        download(args.config, args.cache, args.revision, args.digest)
    print("Verified OCR assets imported.")


if __name__ == "__main__":
    main()
