"""Publish the persistent application identity-signing key."""

import json
import os
from pathlib import Path
import re

from bootstrap_state import _lock, initialize
from bootstrap_worker_secrets import _write


def publish(state_root: Path, output: Path, legacy_directory: Path) -> None:
    if (not state_root.is_absolute() or not output.is_absolute() or
            any(p.is_symlink() for path in (state_root, output) for p in (path, *path.parents))):
        raise ValueError("app_identity_path_invalid")
    target = output / "identity-signing-key"
    selection = state_root / "app-identity-signing-key"
    if (selection.exists() or selection.is_symlink() or target.exists() or target.is_symlink()) and not (state_root / "state").is_dir():
        raise ValueError("app_identity_state_missing")
    initialize(state_root)
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0 or (output.stat().st_mode & 0o027 and any(output.iterdir())):
        raise ValueError("app_identity_permissions_invalid")
    os.chown(output, 0, 10001)
    os.chmod(output, 0o750)
    lock = state_root / ".app-identity.lock"
    if lock.is_symlink():
        raise ValueError("app_identity_path_invalid")
    with _lock(lock):
        if selection.is_symlink() or target.is_symlink():
            raise ValueError("app_identity_path_invalid")
        if selection.exists():
            info = selection.stat()
            if not selection.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size > 4096:
                raise ValueError("app_identity_state_invalid")
            key = selection.read_bytes()
        else:
            if target.exists():
                raise ValueError("app_identity_state_missing")
            database = state_root / "postgres-identity.json"
            if (database.is_symlink() or not database.is_file() or database.stat().st_uid != 0 or
                    database.stat().st_mode & 0o777 != 0o600 or database.stat().st_size > 8192):
                raise ValueError("app_identity_database_unavailable")
            identity = json.loads(database.read_bytes())
            if not isinstance(identity, dict):
                raise ValueError("app_identity_database_unavailable")
            if legacy_directory.is_dir():
                legacy = legacy_directory / "identity-signing-key"
                if legacy.is_symlink() or not legacy.is_file() or legacy.stat().st_size > 4096:
                    raise ValueError("app_identity_legacy_unavailable")
                key = legacy.read_bytes().rstrip(b"\r\n")
            elif identity.get("existingData", True) is not False:
                raise ValueError("app_identity_legacy_required")
            else:
                key = (state_root / "state/secrets/identity-signing-key").read_bytes()
            _validate(key)
            _write(selection, key, 0o600, 0)
        _validate(key)
        if target.exists():
            info = target.stat()
            if (not target.is_file() or info.st_uid != 0 or info.st_gid != 10001 or
                    info.st_mode & 0o777 != 0o440 or info.st_size > 4096 or target.read_bytes() != key):
                raise ValueError("app_identity_conflict")
        else:
            _write(target, key, 0o440, 10001)


def _validate(value: bytes) -> None:
    if not 32 <= len(value) <= 4096 or any(byte < 33 or byte > 126 for byte in value):
        raise ValueError("app_identity_invalid")


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/bootstrap-app-identity"), Path("/legacy/app"))
        print("app_identity_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|app_identity)_[a-z_]{1,80}", code):
            code = "app_identity_unavailable"
        raise SystemExit(code) from None
