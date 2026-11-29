"""Publish immutable configuration assets to a persistent volume."""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import tempfile

from bootstrap_state import _lock, _sync_directory

ASSETS = (
    "scripts/bootstrap.sh", "scripts/edge-entrypoint.sh", "scripts/provision_clamav.py", "scripts/worker_secrets_exec.py",
    "scripts/freshclam-entrypoint.sh", "scripts/edge-acme-entrypoint.sh",
    "infra/edge.conf", "infra/edge-production.conf", "infra/acme-http.conf", "infra/waf.conf", "infra/waf-crs-exclusions.conf",
    "infra/worker-tls.conf", "infra/worker-tls-production.conf", "infra/nats.conf", "infra/nats-entrypoint.sh",
    "infra/otel-collector.yaml", "infra/meta-provider-contract.json", "document/clamd.conf", "document/beta.json",
    "bin/busybox",
)


def _read_sources(source: Path) -> tuple[dict[str, bytes], bytes, str]:
    if not source.is_absolute() or any(p.is_symlink() for p in (source, *source.parents)):
        raise ValueError("bootstrap_assets_source_invalid")
    files = {}
    for relative in ASSETS:
        path = source / relative
        max_size = 4 * 1024 * 1024 if relative == "bin/busybox" else 1048576
        if (any(p.is_symlink() for p in (path, *path.parents)) or not path.is_file()
                or path.stat().st_size > max_size
                or (relative == "bin/busybox" and path.stat().st_mode & 0o111 != 0o111)):
            raise ValueError("bootstrap_asset_unavailable")
        files[relative] = path.read_bytes()
    manifest = json.dumps({name: hashlib.sha256(value).hexdigest() for name, value in files.items()},
                          sort_keys=True, separators=(",", ":")).encode()
    return files, manifest, hashlib.sha256(manifest).hexdigest()


def publish(source: Path, root: Path) -> None:
    if not root.is_absolute() or any(p.is_symlink() for p in (root, *root.parents)):
        raise ValueError("bootstrap_assets_root_invalid")
    files, manifest, revision = _read_sources(source)
    root.mkdir(parents=True, exist_ok=True, mode=0o755)
    lock = root / ".assets.lock"
    if lock.is_symlink():
        raise ValueError("bootstrap_assets_lock_invalid")
    with _lock(lock):
        releases = root / "releases"
        if releases.is_symlink():
            raise ValueError("bootstrap_assets_root_invalid")
        releases.mkdir(mode=0o755, exist_ok=True)
        destination = releases / revision
        if destination.is_symlink():
            raise ValueError("bootstrap_assets_revision_invalid")
        if destination.exists():
            saved, saved_manifest, saved_revision = _read_sources(destination)
            if saved_revision != revision or saved_manifest != manifest or saved != files:
                raise ValueError("bootstrap_assets_revision_invalid")
        else:
            staging = Path(tempfile.mkdtemp(prefix=".assets-staging-", dir=releases))
            try:
                staging.chmod(0o755)
                for name, content in files.items():
                    path = staging / name
                    path.parent.mkdir(parents=True, exist_ok=True, mode=0o755)
                    with path.open("xb") as stream:
                        stream.write(content)
                        os.fchmod(stream.fileno(), 0o755 if name == "bin/busybox" else 0o644)
                        stream.flush()
                        os.fsync(stream.fileno())
                for name in ("scripts", "infra", "document", "bin"):
                    _sync_directory(staging / name)
                _sync_directory(staging)
                os.rename(staging, destination)
                _sync_directory(releases)
            finally:
                if staging.exists():
                    shutil.rmtree(staging)
        current = root / "current"
        if current.exists() and not current.is_symlink():
            raise ValueError("bootstrap_assets_current_invalid")
        if current.is_symlink() and os.readlink(current) == f"releases/{revision}":
            return
        temporary_link = root / f".current-{os.urandom(16).hex()}"
        try:
            temporary_link.symlink_to(f"releases/{revision}", target_is_directory=True)
            os.replace(temporary_link, current)
            _sync_directory(root)
        finally:
            temporary_link.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        publish(Path(os.environ.get("OPENCONNECT_BOOTSTRAP_ASSETS_SOURCE", "/app/bootstrap")),
                Path(os.environ.get("OPENCONNECT_BOOTSTRAP_ASSETS_DIR", "/bootstrap-assets")))
        print("bootstrap_assets_ready")
    except ValueError as exc:
        code = str(exc)
        if not re.fullmatch(r"bootstrap_[a-z_]{1,80}", code):
            code = "bootstrap_assets_invalid"
        raise SystemExit(code) from None
    except OSError:
        raise SystemExit("bootstrap_assets_io_unavailable") from None
    except Exception:
        raise SystemExit("bootstrap_assets_unavailable") from None
