"""Import an approved Cloud LiveUI GGUF without network access."""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import shutil
import tempfile
import time
import urllib.parse
import urllib.request
from pathlib import Path


def _digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


class _ApprovedRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        destination = urllib.parse.urlsplit(newurl)
        host = destination.hostname or ""
        if (destination.scheme != "https" or destination.username or destination.password or
                destination.port not in (None, 443) or
                not (host == "huggingface.co" or host.endswith(".hf.co") or
                     host.endswith(".huggingface.co"))):
            raise ValueError("unapproved model download redirect")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(target: Path, digest: str, *, model_id: str, revision: str, filename: str,
             license_accepted: bool, artifact_reviewed: bool, attempts: int = 3) -> None:
    """Fetch an approved immutable model, verify it, and atomically publish it."""
    if not license_accepted:
        raise ValueError("liveui_model_license_not_accepted")
    if not artifact_reviewed:
        raise ValueError("liveui_model_artifact_not_reviewed")
    if (not re.fullmatch(r"[0-9a-f]{64}", digest) or
            not re.fullmatch(r"[0-9a-f]{40}", revision) or
            not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", model_id) or
            not re.fullmatch(r"[A-Za-z0-9_.-]+\.gguf", filename) or
            not target.is_absolute() or target.suffix != ".gguf" or not 1 <= attempts <= 3 or
            any(part.is_symlink() for part in (target, *target.parents))):
        raise ValueError("invalid model download configuration")
    target.parent.mkdir(parents=True, exist_ok=True)
    if target.is_file() and _digest(target) == digest:
        return
    if target.exists() and not target.is_file():
        raise ValueError("invalid model cache target")
    url = f"https://huggingface.co/{model_id}/resolve/{revision}/{filename}"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), _ApprovedRedirect())
    last_error = None
    for attempt in range(attempts):
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".liveui-download-", delete=False) as writer:
                temporary = Path(writer.name)
                with opener.open(urllib.request.Request(url), timeout=30) as response:
                    size = 0
                    while chunk := response.read(1024 * 1024):
                        size += len(chunk)
                        if size > 8 * 1024 * 1024 * 1024:
                            raise ValueError("model asset exceeds size limit")
                        writer.write(chunk)
                writer.flush()
                os.fsync(writer.fileno())
            if not size or _digest(temporary) != digest:
                raise ValueError("downloaded model digest mismatch")
            if target.is_symlink():
                raise ValueError("invalid model cache target")
            if target.is_file() and _digest(target) == digest:
                return
            os.replace(temporary, target)
            return
        except (OSError, ValueError) as exc:
            last_error = exc
            if attempt + 1 < attempts:
                time.sleep(min(2 ** attempt, 4))
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
    raise ValueError("model download or verification failed") from last_error


def provision(source: Path, target: Path, digest: str, *, license_accepted: bool, artifact_reviewed: bool) -> None:
    if (not license_accepted or not artifact_reviewed or not re.fullmatch(r"[0-9a-f]{64}", digest) or
            not source.is_absolute() or not target.is_absolute() or target.suffix != ".gguf" or
            any(part.is_symlink() for part in (source, *source.parents, target, *target.parents))):
        raise ValueError("invalid model import configuration")
    if not source.is_file() or not 1 <= source.stat().st_size <= 8 * 1024 * 1024 * 1024:
        raise ValueError("model source is unavailable")
    if _digest(source) != digest:
        raise ValueError("model source digest mismatch")
    if target.exists():
        if not target.is_file() or _digest(target) != digest:
            raise ValueError("existing model differs; preserve it and choose a new cache")
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with source.open("rb") as reader, tempfile.NamedTemporaryFile(dir=target.parent, delete=False) as writer:
            temporary = Path(writer.name)
            shutil.copyfileobj(reader, writer, length=1024 * 1024)
        if _digest(temporary) != digest:
            raise ValueError("model source changed during import")
        # A concurrent importer must never overwrite an existing file.
        try:
            os.link(temporary, target)
        except FileExistsError:
            if target.is_symlink() or not target.is_file() or _digest(target) != digest:
                raise ValueError("existing model differs; preserve it and choose a new cache") from None
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="Import an approved LiveUI model from a local file.")
    parser.add_argument("--source", type=Path)
    parser.add_argument("--target", type=Path, required=True)
    parser.add_argument("--digest", required=True)
    parser.add_argument("--license-accepted", required=True)
    parser.add_argument("--artifact-reviewed", required=True)
    parser.add_argument("--mode", choices=("operator-import", "first-start-if-missing", "verify-existing-only"), default="operator-import")
    parser.add_argument("--model-id")
    parser.add_argument("--revision")
    parser.add_argument("--filename")
    args = parser.parse_args()
    if args.mode == "operator-import":
        if args.source is None:
            parser.error("--source is required for operator-import")
        provision(args.source, args.target, args.digest,
                  license_accepted=args.license_accepted == "true", artifact_reviewed=args.artifact_reviewed == "true")
    elif args.mode == "verify-existing-only":
        if (not re.fullmatch(r"[0-9a-f]{64}", args.digest) or not args.target.is_absolute() or
                any(part.is_symlink() for part in (args.target, *args.target.parents)) or
                not args.target.is_file() or _digest(args.target) != args.digest):
            raise ValueError("existing model verification failed")
    else:
        download(args.target, args.digest, model_id=args.model_id or "", revision=args.revision or "",
                 filename=args.filename or "", license_accepted=args.license_accepted == "true",
                 artifact_reviewed=args.artifact_reviewed == "true")
    print("Verified LiveUI model is available.")


if __name__ == "__main__":
    main()
