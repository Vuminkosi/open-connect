"""Persist and publish the MinIO root identity without changing object-store data."""

import json
import os
from pathlib import Path
import re
import secrets
import tempfile

from bootstrap_state import _lock, _sync_directory, initialize

TOKEN = re.compile(r"[-A-Za-z0-9._~!@#%+=:]{3,128}")


def _write(target: Path, value: bytes, mode: int, group: int, *, replace: bool = False) -> None:
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".minio-staging-", delete=False) as stream:
            temporary = Path(stream.name)
            os.fchmod(stream.fileno(), mode)
            os.fchown(stream.fileno(), 0, group)
            stream.write(value)
            stream.flush()
            os.fsync(stream.fileno())
        if replace:
            os.replace(temporary, target)
            temporary = None
        else:
            os.link(temporary, target)
        _sync_directory(target.parent)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def publish(state_root: Path, output: Path, data_root: Path, legacy_user: str = "", legacy_password: str = "",
            *, role: str = "root", forbidden_user: str = "", forbidden_users: tuple[str, ...] = ()) -> None:
    if role not in {"root", "app", "attachment"}:
        raise ValueError("minio_identity_invalid")
    paths = (state_root, output, data_root)
    if any(not path.is_absolute() or any(p.is_symlink() for p in (path, *path.parents)) for path in paths):
        raise ValueError("minio_path_invalid")
    if not data_root.is_dir():
        raise ValueError("minio_data_invalid")
    selection = state_root / f"minio-{role}-identity.json"
    targets = (output / "access-key", output / "secret-key")
    if (selection.exists() or selection.is_symlink()) and not (state_root / "state").is_dir():
        raise ValueError("minio_state_missing")
    initialize(state_root)
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0 or (output.stat().st_mode & 0o027 and any(output.iterdir())):
        raise ValueError("minio_permissions_invalid")
    os.chown(output, 0, 10001)
    os.chmod(output, 0o750)
    lock = state_root / f".minio-{role}.lock"
    if lock.is_symlink():
        raise ValueError("minio_path_invalid")
    with _lock(lock):
        if selection.is_symlink() or any(t.is_symlink() for t in targets):
            raise ValueError("minio_path_invalid")
        attachment_marker = state_root / ".minio-attachment-initialized"
        if role == "attachment":
            if attachment_marker.is_symlink():
                raise ValueError("minio_path_invalid")
            if attachment_marker.exists():
                info = attachment_marker.stat()
                if (not attachment_marker.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size != 32 or
                        attachment_marker.read_bytes() != b"openconnect-minio-attachment-v1\n"):
                    raise ValueError("minio_state_invalid")
                if not selection.exists():
                    raise ValueError("minio_state_missing")
        if selection.exists():
            info = selection.stat()
            if not selection.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size > 8192:
                raise ValueError("minio_state_invalid")
            identity = json.loads(selection.read_bytes())
            if not isinstance(identity, dict) or set(identity) != {"user", "password"}:
                raise ValueError("minio_state_invalid")
            if any(not isinstance(value, str) or not TOKEN.fullmatch(value) for value in identity.values()):
                raise ValueError("minio_state_invalid")
            if "=" in identity["user"] or len(identity["password"]) < 8 or identity["user"] == identity["password"]:
                raise ValueError("minio_state_invalid")
            if (legacy_user and legacy_user != identity["user"]) or (legacy_password and legacy_password != identity["password"]):
                raise ValueError("minio_identity_conflict")
            if identity["user"] in {forbidden_user, *forbidden_users}:
                raise ValueError("minio_app_root_identity_forbidden")
            if role != "root" and len(identity["password"]) > 40:
                raise ValueError("minio_app_secret_length_invalid")
        else:
            if bool(legacy_user) != bool(legacy_password):
                raise ValueError("minio_existing_credentials_required")
            if role == "root" and any(data_root.iterdir()) and not legacy_user:
                if all(t.exists() and t.is_file() for t in targets):
                    infos = [t.stat() for t in targets]
                    if all(info.st_uid == 0 and info.st_gid == 10001 and info.st_mode & 0o777 == 0o440 and info.st_size <= 128 for info in infos):
                        try:
                            adopted_user = targets[0].read_text(encoding="ascii")
                            adopted_password = targets[1].read_text(encoding="ascii")
                            if (TOKEN.fullmatch(adopted_user) and "=" not in adopted_user and
                                    TOKEN.fullmatch(adopted_password) and len(adopted_password) >= 8 and
                                    adopted_user != adopted_password):
                                legacy_user, legacy_password = adopted_user, adopted_password
                        except UnicodeDecodeError:
                            pass
                if not legacy_user:
                    raise ValueError("minio_existing_credentials_required")
            deployment = json.loads((state_root / "state/identity.json").read_bytes())["deployment"].replace("-", "")
            prefix = {"root": "oc", "app": "oa", "attachment": "ob"}[role]
            user = legacy_user or prefix + deployment[:18]
            secret_name = "minio-root-password" if role == "root" else "minio-app-secret"
            password = legacy_password or (secrets.token_urlsafe(30) if role == "attachment" else
                                           (state_root / "state/secrets" / secret_name).read_text(encoding="ascii"))
            # MinIO's service-account API rejects secrets longer than 40 characters.
            # The generated URL-safe secret retains 240 bits in its first 40 characters.
            if role != "root" and not legacy_password:
                password = password[:40]
            if role != "root" and len(password) > 40:
                raise ValueError("minio_app_secret_length_invalid")
            if not TOKEN.fullmatch(user) or "=" in user or not TOKEN.fullmatch(password) or len(password) < 8 or user == password:
                raise ValueError("minio_credential_invalid")
            if user in {forbidden_user, *forbidden_users}:
                raise ValueError("minio_app_root_identity_forbidden")
            identity = {"user": user, "password": password}
            _write(selection, json.dumps(identity, separators=(",", ":")).encode("ascii"), 0o600, 0)
        if role == "attachment" and not attachment_marker.exists():
            _write(attachment_marker, b"openconnect-minio-attachment-v1\n", 0o600, 0)
        for target, value in zip(targets, (identity["user"], identity["password"])):
            expected = value.encode("ascii")
            if target.exists():
                info = target.stat()
                if not target.is_file():
                    raise ValueError("minio_credential_conflict")
                if (info.st_uid == 0 and info.st_gid == 10001 and
                        info.st_mode & 0o777 == 0o440 and info.st_size <= 128 and target.read_bytes() == expected):
                    continue
            _write(target, expected, 0o440, 10001, replace=True)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/bootstrap-minio-root"), Path("/minio-data"),
                os.environ.get("OC_MINIO_ROOT_USER", ""), os.environ.get("OC_MINIO_ROOT_PASSWORD", ""))
        print("minio_root_credential_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|minio)_[a-z_]{1,80}", code):
            code = "minio_root_credential_unavailable"
        raise SystemExit(code) from None
