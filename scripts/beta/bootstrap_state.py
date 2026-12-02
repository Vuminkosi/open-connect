"""Create stable bootstrap identity and internal secrets in a private volume."""

from __future__ import annotations

import contextlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import tempfile
import uuid

SECRET_NAMES = (
    "postgres-password", "nats-app-password", "nats-bootstrap-password",
    "minio-root-password", "minio-app-secret", "worker-token", "scanner-token",
    "worker-signing-key", "identity-signing-key", "meta-proxy-token",
    "fingerprint-hmac-key", "certificate-password",
)
IDENTITY_NAMES = ("deployment", "supervisor-tenant", "inference", "liveui", "voice")


def _sync_directory(path: Path) -> None:
    if os.name != "nt":
        descriptor = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)


def _ensure_marker(root: Path) -> None:
    marker = root / ".initialized"
    if marker.is_symlink():
        raise ValueError("bootstrap_marker_invalid")
    if marker.exists():
        if not marker.is_file() or marker.read_bytes() != b"openconnect-bootstrap-v1\n":
            raise ValueError("bootstrap_marker_invalid") from None
        return
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=root, prefix=".marker-staging-", delete=False) as stream:
            temporary = Path(stream.name)
            stream.write(b"openconnect-bootstrap-v1\n")
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temporary, marker)
        _sync_directory(root)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


@contextlib.contextmanager
def _lock(path: Path):
    with path.open("a+b") as stream:
        if os.name == "nt":
            import msvcrt
            stream.seek(0, os.SEEK_END)
            if stream.tell() == 0:
                stream.write(b"0")
                stream.flush()
            stream.seek(0)
            msvcrt.locking(stream.fileno(), msvcrt.LK_LOCK, 1)
        else:
            import fcntl
            fcntl.flock(stream.fileno(), fcntl.LOCK_EX)
        try:
            yield
        finally:
            if os.name == "nt":
                stream.seek(0)
                msvcrt.locking(stream.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.flock(stream.fileno(), fcntl.LOCK_UN)


def _validate(state: Path) -> None:
    if state.is_symlink() or not state.is_dir():
        raise ValueError("bootstrap_state_invalid")
    manifest = state / "identity.json"
    if manifest.is_symlink() or not manifest.is_file() or manifest.stat().st_size > 4096:
        raise ValueError("bootstrap_identity_missing")
    identity = json.loads(manifest.read_text(encoding="utf-8"))
    if not isinstance(identity, dict) or set(identity) != set(IDENTITY_NAMES):
        raise ValueError("bootstrap_identity_invalid")
    for name in IDENTITY_NAMES:
        try:
            if str(uuid.UUID(identity[name])) != identity[name]:
                raise ValueError
        except (ValueError, TypeError, AttributeError):
            raise ValueError("bootstrap_identity_invalid") from None
    secret_dir = state / "secrets"
    if secret_dir.is_symlink() or not secret_dir.is_dir():
        raise ValueError("bootstrap_secret_directory_invalid")
    for name in SECRET_NAMES:
        path = secret_dir / name
        if path.is_symlink() or not path.is_file() or path.stat().st_size != 43:
            raise ValueError("bootstrap_secret_missing")
        if os.name != "nt" and path.stat().st_mode & 0o077:
            raise ValueError("bootstrap_secret_permissions_invalid")
        value = path.read_text(encoding="ascii")
        if not re.fullmatch(r"[A-Za-z0-9_-]{43}", value):
            raise ValueError("bootstrap_secret_invalid")


def initialize(root: Path) -> None:
    if not root.is_absolute() or any(p.is_symlink() for p in (root, *root.parents)):
        raise ValueError("bootstrap_root_invalid")
    root.mkdir(mode=0o700, parents=True, exist_ok=True)
    if not root.is_dir():
        raise ValueError("bootstrap_root_invalid")
    if os.name != "nt" and root.stat().st_mode & 0o077:
        if root.stat().st_uid != os.geteuid() or any(root.iterdir()):
            raise ValueError("bootstrap_root_permissions_invalid")
        root.chmod(0o700)
    lock = root / ".bootstrap.lock"
    if lock.is_symlink():
        raise ValueError("bootstrap_lock_invalid")
    with _lock(lock):
        state = root / "state"
        marker = root / ".initialized"
        if state.exists() or state.is_symlink():
            _validate(state)
            _ensure_marker(root)
            return
        if marker.exists() or marker.is_symlink():
            raise ValueError("bootstrap_state_missing")
        staging = Path(tempfile.mkdtemp(prefix=".state-staging-", dir=root))
        try:
            secret_dir = staging / "secrets"
            secret_dir.mkdir(mode=0o700)
            for name in SECRET_NAMES:
                path = secret_dir / name
                fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
                with os.fdopen(fd, "w", encoding="ascii") as stream:
                    stream.write(secrets.token_urlsafe(32))
                    stream.flush()
                    os.fsync(stream.fileno())
            identity = {name: str(uuid.uuid4()) for name in IDENTITY_NAMES}
            fd = os.open(staging / "identity.json", os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                json.dump(identity, stream, sort_keys=True)
                stream.flush()
                os.fsync(stream.fileno())
            fd = os.open(staging / "outbox-generation-allowed", os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            with os.fdopen(fd, "wb") as stream:
                stream.write(b"openconnect-outbox-generation-v1\n")
                stream.flush()
                os.fsync(stream.fileno())
            _validate(staging)
            _sync_directory(secret_dir)
            _sync_directory(staging)
            os.rename(staging, state)
            _sync_directory(root)
            _ensure_marker(root)
        finally:
            if staging.exists():
                shutil.rmtree(staging)


if __name__ == "__main__":
    try:
        initialize(Path(os.environ.get("OPENCONNECT_BOOTSTRAP_STATE_DIR", "/bootstrap")))
        print("bootstrap_state_ready")
    except ValueError as exc:
        code = str(exc)
        if not re.fullmatch(r"bootstrap_[a-z_]{1,80}", code):
            code = "bootstrap_state_invalid"
        raise SystemExit(code) from None
    except (OSError, UnicodeError, json.JSONDecodeError):
        raise SystemExit("bootstrap_state_io_unavailable") from None
    except Exception:
        raise SystemExit("bootstrap_state_unavailable") from None
