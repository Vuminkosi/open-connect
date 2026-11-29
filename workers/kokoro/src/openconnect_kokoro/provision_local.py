"""Import the worker's pinned Kokoro artifacts from an operator-provided directory."""

from __future__ import annotations

import argparse
import hashlib
import os
import shutil
import tempfile
import time
import urllib.parse
import urllib.request
from pathlib import Path

from openconnect_kokoro.engine import ARTIFACT_URLS, MODEL_ID, MODEL_SHA256

MODEL_REVISION = "f3ff3571791e39611d31c381e3a41a3af07b4987"


class _ApprovedRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        parsed = urllib.parse.urlsplit(newurl)
        host = parsed.hostname or ""
        if (parsed.scheme != "https" or parsed.username or parsed.password or
                parsed.port not in (None, 443) or
                not (host == "huggingface.co" or host.endswith(".hf.co") or
                     host.endswith(".huggingface.co"))):
            raise ValueError("unapproved model download redirect")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(cache: Path, model_id: str, model_digest: str, *, attempts: int = 3) -> None:
    """Provision pinned artifacts without publishing bytes until each hash is verified."""
    if model_id != MODEL_ID or model_digest != f"sha256:{MODEL_SHA256}" or not cache.is_absolute() or not 1 <= attempts <= 3:
        raise ValueError("invalid model download configuration")
    if any(part.is_symlink() for part in (cache, *cache.parents)):
        raise ValueError("invalid model cache")
    cache.mkdir(parents=True, exist_ok=True)
    root = cache.resolve(strict=True)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), _ApprovedRedirect())
    for relative, (_, expected) in ARTIFACT_URLS.items():
        target = root / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        if not target.parent.resolve(strict=True).is_relative_to(root) or target.is_symlink():
            raise ValueError("model destination is outside the cache")
        if target.is_file():
            with target.open("rb") as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() == expected:
                    continue
        elif target.exists():
            raise ValueError("invalid model cache target")
        url = f"https://huggingface.co/hexgrad/Kokoro-82M/resolve/{MODEL_REVISION}/{relative}"
        last_error = None
        for attempt in range(attempts):
            temporary = None
            try:
                with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".kokoro-download-", delete=False) as writer:
                    temporary = Path(writer.name)
                    with opener.open(urllib.request.Request(url), timeout=120) as response:
                        size = 0
                        while chunk := response.read(1024 * 1024):
                            size += len(chunk)
                            if size > 2 * 1024 * 1024 * 1024:
                                raise ValueError("model asset exceeds size limit")
                            writer.write(chunk)
                    writer.flush()
                    os.fsync(writer.fileno())
                with temporary.open("rb") as stream:
                    if not size or hashlib.file_digest(stream, "sha256").hexdigest() != expected:
                        raise ValueError("model asset digest mismatch")
                if target.is_symlink():
                    raise ValueError("invalid model cache target")
                if target.is_file():
                    with target.open("rb") as stream:
                        if hashlib.file_digest(stream, "sha256").hexdigest() == expected:
                            break
                os.replace(temporary, target)
                break
            except (OSError, ValueError) as exc:
                last_error = exc
                if attempt + 1 < attempts:
                    time.sleep(min(2 ** attempt, 4))
            finally:
                if temporary is not None:
                    temporary.unlink(missing_ok=True)
        else:
            raise ValueError("model download or verification failed") from last_error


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


def verify(cache: Path, model_id: str, model_digest: str) -> None:
    if model_id != MODEL_ID or model_digest != f"sha256:{MODEL_SHA256}" or not cache.is_absolute():
        raise ValueError("invalid model verification configuration")
    if any(part.is_symlink() for part in (cache, *cache.parents)):
        raise ValueError("invalid model cache")
    for relative, (_, expected) in ARTIFACT_URLS.items():
        path = cache / relative
        if any(part.is_symlink() for part in (path, *path.parents)) or not path.is_file():
            raise ValueError("model asset is unavailable")
        with path.open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
                raise ValueError("model asset digest mismatch")


def main() -> None:
    parser = argparse.ArgumentParser(description="Import verified local Kokoro artifacts.")
    parser.add_argument("--source", type=Path)
    parser.add_argument("--cache", type=Path, required=True)
    parser.add_argument("--model-id", required=True)
    parser.add_argument("--model-digest", required=True)
    parser.add_argument("--mode", choices=("operator-import", "first-start-if-missing", "verify-existing-only"), default="operator-import")
    args = parser.parse_args()
    if args.model_id == MODEL_ID and args.model_digest == "REQUIRED_KOKORO_ASSET_SHA256":
        args.model_digest = f"sha256:{MODEL_SHA256}"
    if args.mode == "operator-import":
        if args.source is None:
            parser.error("--source is required for operator-import")
        provision(args.source, args.cache, args.model_id, args.model_digest)
    elif args.mode == "verify-existing-only":
        verify(args.cache, args.model_id, args.model_digest)
    else:
        download(args.cache, args.model_id, args.model_digest)
    print("Verified Kokoro artifacts are available.")


if __name__ == "__main__":
    main()
