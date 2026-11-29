"""Import the worker's pinned Kokoro artifacts from an operator-provided directory."""

from __future__ import annotations

import argparse
import hashlib
import os
import shutil
import tempfile
from pathlib import Path

from openconnect_kokoro.engine import ARTIFACT_URLS, MODEL_ID, MODEL_SHA256


def provision(source: Path, cache: Path, model_id: str, model_digest: str) -> None:
    if model_id != MODEL_ID or model_digest != f"sha256:{MODEL_SHA256}":
        raise ValueError("model identity does not match the pinned Kokoro runtime")
    source = source.resolve(strict=True)
    if not source.is_dir():
        raise ValueError("model source must be a directory")
    # Verify the whole input set before modifying the cache.
    for relative, (_, expected) in ARTIFACT_URLS.items():
        path = (source / relative).resolve(strict=True)
        if not path.is_relative_to(source) or not path.is_file():
            raise ValueError("model asset is outside the source directory")
        with path.open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
                raise ValueError("model asset digest mismatch")

    cache.mkdir(parents=True, exist_ok=True)
    root = cache.resolve(strict=True)
    for relative, (_, expected) in ARTIFACT_URLS.items():
        target = root / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        if not target.parent.resolve(strict=True).is_relative_to(root) or target.is_symlink():
            raise ValueError("model destination is outside the cache")
        if target.exists():
            if not target.is_file():
                raise ValueError("existing model asset differs; preserve the cache")
            with target.open("rb") as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() == expected:
                    continue
            raise ValueError("existing model asset differs; preserve the cache")
        temporary_name = None
        try:
            with (source / relative).open("rb") as reader, tempfile.NamedTemporaryFile(dir=target.parent, delete=False) as writer:
                temporary_name = writer.name
                shutil.copyfileobj(reader, writer, length=1024 * 1024)
            with open(temporary_name, "rb") as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
                    raise ValueError("model asset changed during import")
            # Publish without replacing an artifact created by another initializer.
            try:
                os.link(temporary_name, target)
            except FileExistsError:
                if target.is_symlink() or not target.is_file():
                    raise ValueError("existing model asset differs; preserve the cache") from None
                with target.open("rb") as stream:
                    if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
                        raise ValueError("existing model asset differs; preserve the cache") from None
        finally:
            if temporary_name is not None:
                Path(temporary_name).unlink(missing_ok=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="Import verified local Kokoro artifacts.")
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--cache", type=Path, required=True)
    parser.add_argument("--model-id", required=True)
    parser.add_argument("--model-digest", required=True)
    args = parser.parse_args()
    provision(args.source, args.cache, args.model_id, args.model_digest)
    print("Verified Kokoro artifacts imported.")


if __name__ == "__main__":
    main()
