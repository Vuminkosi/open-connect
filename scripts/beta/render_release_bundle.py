"""Render an image-only beta Compose file from one release's published digests."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import re


NAME = re.compile(r"openconnect-[a-z0-9-]+")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
REVISION = re.compile(r"[0-9a-f]{40}")
VERSION = re.compile(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?")
IMAGE = re.compile(r"^([ \t]*image:[ \t]*)(?:docker\.io/)?vuminkosimatibe/(openconnect-[a-z0-9-]+):latest([ \t]*)$", re.MULTILINE)
CATALOG_DIGESTS = {
    "${OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST:-}": "openconnect-cloud-inference-worker",
    "${OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST:-}": "openconnect-cloud-liveui-worker",
    "${OC_BETA_RELEASE_VOICE_IMAGE_DIGEST:-}": "openconnect-worker-kokoro",
}


def unique_object(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("release_record_invalid")
        result[key] = value
    return result


def render(compose: str, records: list[dict[str, str]], revision: str) -> tuple[str, dict[str, object]]:
    if not REVISION.fullmatch(revision) or not records or re.search(r"^\s*build\s*:", compose, re.MULTILINE):
        raise ValueError("release_input_invalid")
    images: dict[str, str] = {}
    versions: set[str] = set()
    for record in records:
        if not isinstance(record, dict) or set(record) != {"name", "digest", "revision", "version"}:
            raise ValueError("release_record_invalid")
        name, digest, source, version = (record[key] for key in ("name", "digest", "revision", "version"))
        if (not all(isinstance(value, str) for value in (name, digest, source, version)) or
                not NAME.fullmatch(name) or not DIGEST.fullmatch(digest) or digest == "sha256:" + "0" * 64 or
                source != revision or not VERSION.fullmatch(version) or name in images):
            raise ValueError("release_record_invalid")
        images[name] = digest
        versions.add(version)
    if len(versions) != 1:
        raise ValueError("release_version_mismatch")
    version = versions.pop()
    required = {match.group(2) for match in IMAGE.finditer(compose)}
    image_lines = re.findall(r"^[ \t]*image:[ \t]*[^\n]*openconnect-[a-z0-9-]+[^\n]*$", compose, re.MULTILINE)
    if not required or len(image_lines) != len(list(IMAGE.finditer(compose))) or not required <= images.keys():
        raise ValueError("release_image_coverage_invalid")
    rendered = IMAGE.sub(lambda match: f"{match.group(1)}docker.io/vuminkosimatibe/{match.group(2)}:{version}@{images[match.group(2)]}{match.group(3)}", compose)
    if re.search(r"^  catalog-manifest-init:\s*$", compose, re.MULTILINE):
        for marker, name in CATALOG_DIGESTS.items():
            if rendered.count(marker) != 1 or name not in required:
                raise ValueError("release_catalog_image_coverage_invalid")
            rendered = rendered.replace(marker, images[name])
    metadata = {"schemaVersion": "openconnect.beta.release/v1", "revision": revision, "version": version,
                "images": {name: images[name] for name in sorted(required)}}
    return rendered, metadata


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--compose", type=Path, required=True)
    parser.add_argument("--records", type=Path, required=True)
    parser.add_argument("--environment-template", type=Path, required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    paths = sorted(args.records.glob("*.json"))
    records = [json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique_object) for path in paths]
    rendered, metadata = render(args.compose.read_text(encoding="utf-8"), records, args.revision)
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "docker-compose-beta-prod.yml").write_text(rendered, encoding="utf-8", newline="\n")
    (args.output / "env.beta-prod.example").write_text(args.environment_template.read_text(encoding="utf-8"), encoding="utf-8", newline="\n")
    (args.output / "release-metadata.json").write_text(json.dumps(metadata, indent=2, sort_keys=True) + "\n", encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
