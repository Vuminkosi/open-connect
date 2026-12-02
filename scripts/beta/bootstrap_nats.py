"""Persist NATS identities and publish separate application and bootstrap credentials."""

import json
import os
from pathlib import Path
import re
import tempfile

from bootstrap_state import _lock, _sync_directory, initialize

TOKEN = re.compile(r"[A-Za-z0-9_-]{1,128}")
PASSWORD = re.compile(r"[-A-Za-z0-9._~!@#%+=:]{1,128}")


def publish(state_root: Path, app_output: Path, boot_output: Path, data_root: Path,
            app_user: str, boot_user: str, app_password: str = "", boot_password: str = "") -> None:
    paths = (state_root, app_output, boot_output, data_root)
    if any(not path.is_absolute() or any(p.is_symlink() for p in (path, *path.parents)) for path in paths):
        raise ValueError("nats_path_invalid")
    if not data_root.is_dir() or not TOKEN.fullmatch(app_user) or not TOKEN.fullmatch(boot_user) or app_user == boot_user:
        raise ValueError("nats_identity_invalid")
    selection = state_root / "nats-identity.json"
    targets = (app_output / "password", boot_output / "password")
    if (selection.exists() or selection.is_symlink() or any(t.exists() or t.is_symlink() for t in targets)) and not (state_root / "state").is_dir():
        raise ValueError("nats_state_missing")
    initialize(state_root)
    for output in (app_output, boot_output):
        output.mkdir(mode=0o750, parents=True, exist_ok=True)
        if not output.is_dir() or output.stat().st_uid != 0 or (output.stat().st_mode & 0o027 and any(output.iterdir())):
            raise ValueError("nats_permissions_invalid")
        os.chown(output, 0, 10001)
        os.chmod(output, 0o750)
    lock = state_root / ".nats.lock"
    if lock.is_symlink():
        raise ValueError("nats_path_invalid")
    with _lock(lock):
        if selection.is_symlink() or any(t.is_symlink() for t in targets):
            raise ValueError("nats_path_invalid")
        if selection.exists():
            info = selection.stat()
            if not selection.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size > 8192:
                raise ValueError("nats_state_invalid")
            identity = json.loads(selection.read_bytes())
            if not isinstance(identity, dict) or set(identity) != {"app_user", "boot_user", "app_password", "boot_password"}:
                raise ValueError("nats_state_invalid")
            if (any(not isinstance(identity[key], str) or not TOKEN.fullmatch(identity[key]) for key in ("app_user", "boot_user")) or
                    any(not isinstance(identity[key], str) or not PASSWORD.fullmatch(identity[key]) for key in ("app_password", "boot_password"))):
                raise ValueError("nats_state_invalid")
            if identity["app_user"] == identity["boot_user"] or identity["app_password"] == identity["boot_password"]:
                raise ValueError("nats_state_invalid")
            if (identity["app_user"] != app_user or identity["boot_user"] != boot_user or
                    app_password and identity["app_password"] != app_password or
                    boot_password and identity["boot_password"] != boot_password):
                raise ValueError("nats_identity_conflict")
        else:
            if any(t.exists() for t in targets):
                raise ValueError("nats_state_missing")
            if any(data_root.iterdir()) and (not app_password or not boot_password):
                raise ValueError("nats_existing_credentials_required")
            app_password = app_password or (state_root / "state/secrets/nats-app-password").read_text(encoding="ascii")
            boot_password = boot_password or (state_root / "state/secrets/nats-bootstrap-password").read_text(encoding="ascii")
            if not PASSWORD.fullmatch(app_password) or not PASSWORD.fullmatch(boot_password) or app_password == boot_password:
                raise ValueError("nats_credential_invalid")
            identity = {"app_user": app_user, "boot_user": boot_user, "app_password": app_password, "boot_password": boot_password}
            _write(selection, json.dumps(identity, separators=(",", ":")).encode("ascii"), 0o600, 0)
        for target, value in zip(targets, (identity["app_password"], identity["boot_password"])):
            if target.exists():
                info = target.stat()
                if (not target.is_file() or info.st_uid != 0 or info.st_gid != 10001 or
                        info.st_mode & 0o777 != 0o440 or info.st_size > 128 or target.read_bytes() != value.encode("ascii")):
                    raise ValueError("nats_credential_conflict")
            else:
                _write(target, value.encode("ascii"), 0o440, 10001)


def _write(target: Path, content: bytes, mode: int, group: int) -> None:
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".nats-staging-", delete=False) as stream:
            temporary = Path(stream.name)
            os.fchmod(stream.fileno(), mode)
            os.fchown(stream.fileno(), 0, group)
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temporary, target)
        _sync_directory(target.parent)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/bootstrap-nats-app"), Path("/bootstrap-nats-admin"),
                Path("/nats-data"), os.environ.get("NATS_APP_USER", "openconnect_app"),
                os.environ.get("NATS_BOOTSTRAP_USER", "openconnect_bootstrap"),
                os.environ.get("NATS_APP_PASSWORD", ""), os.environ.get("NATS_BOOTSTRAP_PASSWORD", ""))
        print("nats_credentials_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|nats)_[a-z_]{1,80}", code):
            code = "nats_credentials_unavailable"
        raise SystemExit(code) from None
