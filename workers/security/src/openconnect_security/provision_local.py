"""Provision explicitly enabled security detectors from local, pinned assets."""

from __future__ import annotations

import argparse
import importlib.util
import json
import re
import shutil
from pathlib import Path

from openconnect_security.runtime_cache import RuntimeModelCacheManager, RuntimeModelManifest

DETECTORS = {
    "gliner-pii": "gliner",
    "deberta-injection": "transformers",
    "paddle-ocr": "paddleocr",
    "yunet": "cv2",
}


def provision(source: Path, cache: Path, enabled: list[str], *, license_accepted: bool) -> None:
    if not enabled:
        return
    if len(set(enabled)) != len(enabled) or any(name not in DETECTORS for name in enabled):
        raise ValueError("unsupported security detector")
    if any(importlib.util.find_spec(DETECTORS[name]) is None for name in enabled):
        raise ValueError("enabled security detector runtime dependency is missing")
    source = source.resolve(strict=True)
    bundle_file = source / "manifests.json"
    if not source.is_dir() or bundle_file.stat().st_size > 1_048_576:
        raise ValueError("invalid security model bundle")
    bundle = json.loads(bundle_file.read_bytes())
    if not isinstance(bundle, dict):
        raise TypeError("invalid security model bundle")
    manifests = {}
    for detector in enabled:
        manifest = RuntimeModelManifest.model_validate(bundle.get(detector))
        if (manifest.workerKind != "security" or not re.fullmatch(r"[0-9a-f]{40}|[0-9a-f]{64}", manifest.immutableRevision)
                or any(asset.sizeBytes <= 0 for asset in manifest.assets)):
            raise ValueError("invalid security model manifest")
        manifests[detector] = manifest

    for detector, manifest in manifests.items():
        model_source = (source / detector).resolve(strict=True)
        if not model_source.is_relative_to(source) or not model_source.is_dir():
            raise ValueError("security model source is outside the bundle")

        def copy_asset(asset, target: Path, model_source: Path = model_source) -> None:
            original = (model_source / asset.relativePath).resolve(strict=True)
            if not original.is_relative_to(model_source) or not original.is_file():
                raise ValueError("security model asset is outside the bundle")
            with original.open("rb") as reader, target.open("xb") as writer:
                shutil.copyfileobj(reader, writer, length=1024 * 1024)

        result = RuntimeModelCacheManager(cache, "security").provision_or_verify(
            manifest, license_accepted=license_accepted, asset_fetcher=copy_asset,
        )
        if not result.ready:
            raise ValueError(f"security model verification failed: {result.reason}")


def main() -> None:
    import os

    parser = argparse.ArgumentParser(description="Import enabled security models from a local bundle.")
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--cache", type=Path, required=True)
    args = parser.parse_args()
    names = {"OC_SECURITY_GLINER_ENABLED": "gliner-pii", "OC_SECURITY_DEBERTA_ENABLED": "deberta-injection",
             "OC_SECURITY_PADDLEOCR_ENABLED": "paddle-ocr", "OC_SECURITY_YUNET_ENABLED": "yunet",
             "OC_SECURITY_QWEN3GUARD_ENABLED": "qwen3guard"}
    enabled = []
    for variable, detector in names.items():
        value = os.environ.get(variable, "false").lower()
        if value not in {"true", "false"}:
            raise ValueError("invalid detector setting")
        if value == "true":
            enabled.append(detector)
    provision(args.source, args.cache, enabled, license_accepted=os.environ.get("LICENSE_ACCEPTED", "false").lower() == "true")
    print("Security model initialization completed.")


if __name__ == "__main__":
    main()
