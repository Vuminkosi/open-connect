"""Publish narrowly scoped internal TLS identities to per-service volumes."""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile

from bootstrap_pki import _validate
from bootstrap_state import _lock, _sync_directory


ROLES = {
    "cloud-gateway": {
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/gateway-authority-client/tls.crt",
        "authority-client.key": "identities/gateway-authority-client/tls.key",
        "inference-client.crt": "identities/gateway-inference-client/tls.crt",
        "inference-client.key": "identities/gateway-inference-client/tls.key",
        "liveui-client.crt": "identities/gateway-liveui-client/tls.crt",
        "liveui-client.key": "identities/gateway-liveui-client/tls.key",
        "worker-tls-client.crt": "identities/gateway-worker-tls-client/tls.crt",
        "worker-tls-client.key": "identities/gateway-worker-tls-client/tls.key",
        "worker-server-ca.crt": "authorities/worker-server/ca.crt",
    },
    "inference": {
        "server.crt": "identities/inference-server/tls.crt",
        "server.key": "identities/inference-server/tls.key",
        "server-ca.crt": "authorities/worker-server/ca.crt",
        "gateway-client-ca.crt": "authorities/inference-client/ca.crt",
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/inference-authority-client/tls.crt",
        "authority-client.key": "identities/inference-authority-client/tls.key",
        "health-client.crt": "identities/health-inference-client/tls.crt",
        "health-client.key": "identities/health-inference-client/tls.key",
    },
    "liveui": {
        "server.crt": "identities/liveui-server/tls.crt",
        "server.key": "identities/liveui-server/tls.key",
        "server-ca.crt": "authorities/worker-server/ca.crt",
        "gateway-client-ca.crt": "authorities/liveui-client/ca.crt",
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/liveui-authority-client/tls.crt",
        "authority-client.key": "identities/liveui-authority-client/tls.key",
        "health-client.crt": "identities/health-liveui-client/tls.crt",
        "health-client.key": "identities/health-liveui-client/tls.key",
    },
    "voice": {
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/voice-authority-client/tls.crt",
        "authority-client.key": "identities/voice-authority-client/tls.key",
    },
    "worker-tls": {
        "server.crt": "identities/worker-tls-server/tls.crt",
        "server.key": "identities/worker-tls-server/tls.key",
        "ca.crt": "authorities/worker-server/ca.crt",
        "client-ca.crt": "authorities/worker-tls-client/ca.crt",
    },
    "docs-worker": {
        "client.crt": "identities/docs-worker-client/tls.crt",
        "client.key": "identities/docs-worker-client/tls.key",
        "ca.crt": "authorities/worker-server/ca.crt",
    },
    "app-worker": {
        "client.crt": "identities/app-worker-client/tls.crt",
        "client.key": "identities/app-worker-client/tls.key",
        "ca.crt": "authorities/worker-server/ca.crt",
    },
}


def _regular_bytes(path: Path, maximum: int = 32768) -> bytes:
    if any(part.is_symlink() for part in (path, *path.parents)) or not path.is_file():
        raise ValueError("pki_export_source_invalid")
    with path.open("rb") as stream:
        data = stream.read(maximum + 1)
    if not data or len(data) > maximum:
        raise ValueError("pki_export_source_invalid")
    return data


def publish(state: Path, output: Path, role: str, group: int = 10001, *, validated: bool = False) -> None:
    if role not in ROLES or not output.is_absolute() or any(p.is_symlink() for p in (output, *output.parents)):
        raise ValueError("pki_export_path_invalid")
    if not validated:
        _validate(state)
    contents = {name: _regular_bytes(state / source) for name, source in ROLES[role].items()}
    manifest = json.dumps({name: hashlib.sha256(data).hexdigest() for name, data in contents.items()},
                          sort_keys=True, separators=(",", ":")).encode("ascii")
    revision = hashlib.sha256(manifest).hexdigest()
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0:
        raise ValueError("pki_export_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("pki_export_permissions_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = output / ".export.lock"
    if lock.is_symlink():
        raise ValueError("pki_export_output_invalid")
    with _lock(lock):
        current = output / "current"
        if current.exists() and not current.is_symlink():
            raise ValueError("pki_export_current_invalid")
        if current.is_symlink() and os.readlink(current) != f"releases/{revision}":
            raise ValueError("pki_export_rotation_required")
        releases = output / "releases"
        if releases.is_symlink():
            raise ValueError("pki_export_output_invalid")
        releases.mkdir(mode=0o750, exist_ok=True)
        os.chown(releases, 0, group)
        os.chmod(releases, 0o750)
        destination = releases / revision
        if destination.is_symlink():
            raise ValueError("pki_export_revision_invalid")
        if destination.exists():
            if (not destination.is_dir() or destination.stat().st_uid != 0 or destination.stat().st_gid != group or
                    destination.stat().st_mode & 0o777 != 0o750 or
                    {p.name for p in destination.iterdir()} != set(contents)):
                raise ValueError("pki_export_revision_invalid")
            for name, expected in contents.items():
                path = destination / name
                if (_regular_bytes(path) != expected or path.stat().st_uid != 0 or path.stat().st_gid != group or
                        path.stat().st_mode & 0o777 != 0o440):
                    raise ValueError("pki_export_revision_invalid")
        else:
            staging = Path(tempfile.mkdtemp(prefix=".export-staging-", dir=releases))
            try:
                os.chown(staging, 0, group)
                os.chmod(staging, 0o750)
                for name, data in contents.items():
                    path = staging / name
                    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o440)
                    with os.fdopen(fd, "wb") as stream:
                        os.fchmod(stream.fileno(), 0o440)
                        os.fchown(stream.fileno(), 0, group)
                        stream.write(data)
                        stream.flush()
                        os.fsync(stream.fileno())
                _sync_directory(staging)
                os.rename(staging, destination)
                _sync_directory(releases)
            finally:
                if staging.exists():
                    shutil.rmtree(staging)
        if current.is_symlink() and os.readlink(current) == f"releases/{revision}":
            return
        temporary = output / f".current-{os.urandom(16).hex()}"
        try:
            temporary.symlink_to(f"releases/{revision}", target_is_directory=True)
            os.replace(temporary, current)
            _sync_directory(output)
        finally:
            temporary.unlink(missing_ok=True)
