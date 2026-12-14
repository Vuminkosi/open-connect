"""Import an approved Cloud inference GGUF without network access."""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import shutil
import tempfile
from pathlib import Path


def _digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def provision(source: Path, target: Path, digest: str, *, license_accepted: bool, artifact_reviewed: bool) -> None:
    if (not license_accepted or not artifact_reviewed or not re.fullmatch(r"sha256:[0-9a-f]{64}", digest) or
            not source.is_absolute() or not target.is_absolute() or target.suffix != ".gguf" or
            any(part.is_symlink() for part in (source, *source.parents, target, *target.parents))):
        raise ValueError("invalid model import configuration")
    if not source.is_file() or not 1 <= source.stat().st_size <= 8 * 1024 * 1024 * 1024:
        raise ValueError("model source is unavailable")
    if _digest(source) != digest[7:]:
        raise ValueError("model source digest mismatch")
    if target.exists():
        if not target.is_file() or _digest(target) != digest[7:]:
            raise ValueError("existing model differs; preserve it and choose a new cache")
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with source.open("rb") as reader, tempfile.NamedTemporaryFile(dir=target.parent, delete=False) as writer:
            temporary = Path(writer.name)
            shutil.copyfileobj(reader, writer, length=1024 * 1024)
        if _digest(temporary) != digest[7:]:
            raise ValueError("model source changed during import")
        # A concurrent importer must never overwrite an existing file.
        try:
            os.link(temporary, target)
        except FileExistsError:
            if target.is_symlink() or not target.is_file() or _digest(target) != digest[7:]:
                raise ValueError("existing model differs; preserve it and choose a new cache") from None
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="Import an approved inference model from a local file.")
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--target", type=Path, required=True)
    parser.add_argument("--digest", required=True)
    parser.add_argument("--license-accepted", required=True)
    parser.add_argument("--artifact-reviewed", required=True)
    args = parser.parse_args()
    provision(args.source, args.target, args.digest,
              license_accepted=args.license_accepted == "true", artifact_reviewed=args.artifact_reviewed == "true")
    print("Verified inference model imported.")


if __name__ == "__main__":
    main()
