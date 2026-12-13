"""Import operator-provided, hash-pinned ClamAV CVD files without network access."""

import hashlib
import json
import os
import re
import shutil
import sys
import tempfile
from pathlib import Path

ALLOWED = {"main.cvd", "daily.cvd", "bytecode.cvd"}
REQUIRED = {"main.cvd", "daily.cvd"}
PARTIAL_NAME = re.compile(r"^\.openconnect-clamav-[a-z0-9_]{8}\.partial$")


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate manifest field")
        result[key] = value
    return result


def digest_file(path):
    if path.is_symlink() or not path.is_file() or not 0 < path.stat().st_size <= 1024 * 1024 * 1024:
        raise ValueError("invalid signature file")
    with path.open("rb") as source:
        return "sha256:" + hashlib.file_digest(source, "sha256").hexdigest()


def provision(source, manifest, target):
    source, manifest, target = Path(source), Path(manifest), Path(target)
    if not all(path.is_absolute() for path in (source, manifest, target)):
        raise ValueError("absolute paths required")
    if source.is_symlink() or not source.is_dir() or target.is_symlink() or not target.is_dir() or manifest.is_symlink():
        raise ValueError("invalid input path")
    with manifest.open("rb") as reader:
        raw = reader.read(4097)
    if not raw or len(raw) > 4096:
        raise ValueError("invalid manifest")
    value = json.loads(raw, object_pairs_hook=unique_object)
    if not isinstance(value, dict) or set(value) != {"files"} or not isinstance(value["files"], dict):
        raise ValueError("invalid manifest")
    files = value["files"]
    if not REQUIRED <= set(files) <= ALLOWED or any(not isinstance(v, str) or not re.fullmatch(r"sha256:[0-9a-f]{64}", v) for v in files.values()):
        raise ValueError("invalid manifest")
    for item in target.iterdir():
        if item.is_symlink() or not item.is_file():
            raise ValueError("existing signature database differs")
        if item.name not in files and not PARTIAL_NAME.fullmatch(item.name):
            raise ValueError("existing signature database differs")
    for name, expected in files.items():
        if digest_file(source / name) != expected:
            raise ValueError("signature source digest mismatch")
        existing = target / name
        if existing.exists() and digest_file(existing) != expected:
            raise ValueError("existing signature database differs")
    for name, expected in files.items():
        destination = target / name
        if destination.exists():
            continue
        temporary = None
        try:
            with (source / name).open("rb") as reader, tempfile.NamedTemporaryFile(dir=target, prefix=".openconnect-clamav-", suffix=".partial", delete=False) as writer:
                temporary = Path(writer.name)
                shutil.copyfileobj(reader, writer, length=1024 * 1024)
            if digest_file(temporary) != expected:
                raise ValueError("signature source changed during import")
            try:
                os.link(temporary, destination)
            except FileExistsError:
                if digest_file(destination) != expected:
                    raise ValueError("existing signature database differs") from None
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        if len(sys.argv) != 4:
            raise ValueError("invalid arguments")
        provision(*sys.argv[1:])
    except (ValueError, OSError, UnicodeError, json.JSONDecodeError):
        print("ClamAV signature import failed", file=sys.stderr)
        sys.exit(1)
