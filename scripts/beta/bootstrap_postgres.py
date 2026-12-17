"""Persist and publish the PostgreSQL credential without rotating existing data."""

import json
import os
from pathlib import Path
import re
import tempfile

from bootstrap_state import _lock, _sync_directory, initialize


def _validate(username: str, password: str) -> None:
    if not isinstance(username, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,63}", username):
        raise ValueError("postgres_identity_invalid")
    if (not isinstance(password, str) or not 1 <= len(password.encode("utf-8")) <= 4096 or
            any(ord(char) < 33 or ord(char) == 127 for char in password)):
        raise ValueError("postgres_credential_invalid")


def publish(state_root: Path, output: Path, username: str, legacy_password: str = "", group: int = 10001,
            data_root: Path | None = None) -> None:
    if (not state_root.is_absolute() or not output.is_absolute() or
            any(p.is_symlink() for p in (state_root, *state_root.parents, output, *output.parents))):
        raise ValueError("postgres_path_invalid")
    target = output / "password"
    selection = state_root / "postgres-identity.json"
    if (selection.exists() or selection.is_symlink()) and not (state_root / "state").is_dir():
        raise ValueError("postgres_state_missing")
    initialize(state_root)
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0:
        raise ValueError("postgres_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("postgres_permissions_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = state_root / ".postgres.lock"
    if lock.is_symlink():
        raise ValueError("postgres_path_invalid")
    with _lock(lock):
        if selection.is_symlink() or target.is_symlink():
            raise ValueError("postgres_path_invalid")
        if selection.exists():
            info = selection.stat()
            if not selection.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size > 8192:
                raise ValueError("postgres_state_invalid")
            identity = json.loads(selection.read_bytes())
            if (not isinstance(identity, dict) or set(identity) not in ({"username", "password"}, {"username", "password", "existingData"}) or
                    "existingData" in identity and type(identity["existingData"]) is not bool):
                raise ValueError("postgres_state_invalid")
            _validate(identity["username"], identity["password"])
            if identity["username"] != username or (legacy_password and identity["password"] != legacy_password):
                raise ValueError("postgres_identity_conflict")
        else:
            existing_data = True
            if data_root is not None:
                if (not data_root.is_absolute() or any(p.is_symlink() for p in (data_root, *data_root.parents)) or
                        not data_root.is_dir()):
                    raise ValueError("postgres_data_invalid")
                existing_data = any(data_root.iterdir())
            adopted_password = ""
            if not legacy_password and existing_data:
                if target.exists() and target.is_file():
                    info = target.stat()
                    if (info.st_uid == 0 and info.st_gid == group and
                            info.st_mode & 0o777 == 0o440 and 1 <= info.st_size <= 4096):
                        try:
                            adopted_password = target.read_text(encoding="utf-8")
                            _validate(username, adopted_password)
                        except (UnicodeDecodeError, ValueError):
                            adopted_password = ""
                if not adopted_password and data_root is not None:
                    raise ValueError("postgres_existing_credential_required")
            password = legacy_password or adopted_password or (state_root / "state/secrets/postgres-password").read_text(encoding="ascii")
            _validate(username, password)
            identity = {"username": username, "password": password, "existingData": existing_data}
            temporary = None
            try:
                with tempfile.NamedTemporaryFile(dir=state_root, prefix=".postgres-state-", delete=False) as stream:
                    temporary = Path(stream.name)
                    os.fchmod(stream.fileno(), 0o600)
                    stream.write(json.dumps(identity, separators=(",", ":")).encode("utf-8"))
                    stream.flush()
                    os.fsync(stream.fileno())
                os.link(temporary, selection)
                _sync_directory(state_root)
            finally:
                if temporary is not None:
                    temporary.unlink(missing_ok=True)
        secret = identity["password"].encode("utf-8")
        if target.exists():
            info = target.stat()
            if not target.is_file():
                raise ValueError("postgres_permissions_invalid")
            if (info.st_uid == 0 and info.st_gid == group and
                    info.st_mode & 0o777 == 0o440 and info.st_size <= 4096 and target.read_bytes() == secret):
                return
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(dir=output, prefix=".postgres-secret-", delete=False) as stream:
                temporary = Path(stream.name)
                os.fchmod(stream.fileno(), 0o440)
                os.fchown(stream.fileno(), 0, group)
                stream.write(secret)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, target)
            temporary = None
            _sync_directory(output)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/bootstrap-postgres"),
                os.environ.get("POSTGRES_USER", "openconnect"), os.environ.get("POSTGRES_PASSWORD", ""),
                data_root=Path("/postgres-data"))
        print("postgres_credential_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|postgres)_[a-z_]{1,80}", code):
            code = "postgres_credential_unavailable"
        raise SystemExit(code) from None
