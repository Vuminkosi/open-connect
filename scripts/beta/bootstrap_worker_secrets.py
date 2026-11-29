"""Persist worker authentication credentials and publish them by role."""

import base64
import json
import os
from pathlib import Path
import re
import tempfile

from bootstrap_state import _lock, _sync_directory, initialize

ROLES = {"worker-token": "OPENCONNECT_WORKER_TOKEN", "scan-token": "OPENCONNECT_SCAN_TOKEN",
         "signing-key": "OPENCONNECT_WORKER_SIGNING_KEY"}


def _validate(name: str, value: str) -> None:
    if not isinstance(value, str):
        raise ValueError("worker_secret_invalid")
    if name == "signing-key":
        if not re.fullmatch(r"[0-9a-f]{64,256}", value) or len(value) % 2:
            raise ValueError("worker_secret_invalid")
    elif not 12 <= len(value) <= 1024 or any(ord(char) < 33 or ord(char) > 126 for char in value):
        raise ValueError("worker_secret_invalid")


def _write(target: Path, value: bytes, mode: int, group: int) -> None:
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".worker-secret-", delete=False) as stream:
            temporary = Path(stream.name)
            os.fchmod(stream.fileno(), mode)
            os.fchown(stream.fileno(), 0, group)
            stream.write(value)
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temporary, target)
        _sync_directory(target.parent)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def publish(state_root: Path, exports: Path, legacy: dict[str, str] | None = None) -> None:
    legacy = legacy or {}
    if set(legacy) - set(ROLES):
        raise ValueError("worker_secret_invalid")
    paths = (state_root, exports)
    if any(not path.is_absolute() or any(p.is_symlink() for p in (path, *path.parents)) for path in paths):
        raise ValueError("worker_secret_path_invalid")
    outputs = {name: exports / name for name in ROLES}
    if any(not path.is_dir() or path.is_symlink() for path in outputs.values()):
        raise ValueError("worker_secret_volume_missing")
    selection = state_root / "worker-secrets.json"
    if (selection.exists() or selection.is_symlink() or any((p / "value").exists() or (p / "value").is_symlink() for p in outputs.values())) and not (state_root / "state").is_dir():
        raise ValueError("worker_secret_state_missing")
    initialize(state_root)
    for path in outputs.values():
        if path.stat().st_uid != 0 or (path.stat().st_mode & 0o027 and any(path.iterdir())):
            raise ValueError("worker_secret_permissions_invalid")
        os.chown(path, 0, 10001)
        os.chmod(path, 0o750)
    lock = state_root / ".worker-secrets.lock"
    if lock.is_symlink():
        raise ValueError("worker_secret_path_invalid")
    with _lock(lock):
        if selection.is_symlink() or any((p / "value").is_symlink() for p in outputs.values()):
            raise ValueError("worker_secret_path_invalid")
        if selection.exists():
            info = selection.stat()
            if not selection.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size > 8192:
                raise ValueError("worker_secret_state_invalid")
            secrets = json.loads(selection.read_bytes())
            if not isinstance(secrets, dict) or set(secrets) != set(ROLES):
                raise ValueError("worker_secret_state_invalid")
            if secrets["worker-token"] == secrets["scan-token"]:
                raise ValueError("worker_secret_state_invalid")
            for name, value in secrets.items():
                _validate(name, value)
                supplied = legacy.get(name, "")
                if supplied and (supplied.lower() if name == "signing-key" else supplied) != value:
                    raise ValueError("worker_secret_conflict")
        else:
            if any((path / "value").exists() for path in outputs.values()):
                raise ValueError("worker_secret_state_missing")
            secrets = {}
            for name in ROLES:
                source = {"worker-token": "worker-token", "scan-token": "scanner-token", "signing-key": "worker-signing-key"}[name]
                saved = (state_root / "state/secrets" / source).read_text(encoding="ascii")
                generated = base64.urlsafe_b64decode(saved + "=").hex() if name == "signing-key" else saved
                value = legacy.get(name) or generated
                if name == "signing-key":
                    value = value.lower()
                _validate(name, value)
                secrets[name] = value
            if secrets["worker-token"] == secrets["scan-token"]:
                raise ValueError("worker_secret_conflict")
            _write(selection, json.dumps(secrets, separators=(",", ":")).encode("ascii"), 0o600, 0)
        for name, path in outputs.items():
            target = path / "value"
            value = secrets[name].encode("ascii")
            if target.exists():
                info = target.stat()
                if (not target.is_file() or info.st_uid != 0 or info.st_gid != 10001 or
                        info.st_mode & 0o777 != 0o440 or info.st_size > 1024 or target.read_bytes() != value):
                    raise ValueError("worker_secret_conflict")
            else:
                _write(target, value, 0o440, 10001)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/exports"),
                {name: value for name, variable in ROLES.items() if (value := os.environ.get(variable))})
        print("worker_secrets_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|worker_secret)_[a-z_]{1,80}", code):
            code = "worker_secret_unavailable"
        raise SystemExit(code) from None
