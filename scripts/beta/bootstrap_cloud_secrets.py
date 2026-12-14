"""Persist gateway fingerprint keys and distinct inference and LiveUI tokens."""

import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import re

from bootstrap_state import _lock, initialize
from bootstrap_worker_secrets import _write

KEY_ID = re.compile(r"[A-Za-z0-9_-]{1,64}")


def _file(directory: Path, name: str, maximum: int = 4096) -> str:
    path = directory / name
    if path.is_symlink() or not path.is_file():
        raise ValueError("cloud_secret_legacy_unavailable")
    with path.open("rb") as stream:
        raw = stream.read(maximum + 1)
    if not raw or len(raw) > maximum:
        raise ValueError("cloud_secret_legacy_invalid")
    if raw.endswith(b"\r\n"):
        raw = raw[:-2]
    elif raw.endswith(b"\n"):
        raw = raw[:-1]
    return raw.decode("ascii")


def _token(value: str) -> None:
    if not isinstance(value, str) or not 12 <= len(value) <= 512 or any(ord(c) < 33 or ord(c) > 126 for c in value):
        raise ValueError("cloud_secret_invalid")


def _keyring(value: str, active: str) -> None:
    if (not isinstance(value, str) or len(value) > 4096 or value.endswith(("\r", "\n")) or
            any(ord(char) < 32 and char not in "\r\n" for char in value) or
            re.search(r"\r(?!\n)", value) or not KEY_ID.fullmatch(active)):
        raise ValueError("cloud_secret_keyring_invalid")
    entries = value.splitlines()
    if not 1 <= len(entries) <= 16:
        raise ValueError("cloud_secret_keyring_invalid")
    ids = set()
    for entry in entries:
        parts = entry.split(":")
        if len(parts) != 2 or not KEY_ID.fullmatch(parts[0]) or parts[0] in ids:
            raise ValueError("cloud_secret_keyring_invalid")
        key = base64.b64decode(parts[1], validate=True)
        if not 32 <= len(key) <= 64 or base64.b64encode(key).decode("ascii") != parts[1]:
            raise ValueError("cloud_secret_keyring_invalid")
        ids.add(parts[0])
    if active not in ids:
        raise ValueError("cloud_secret_keyring_invalid")


def publish(state_root: Path, exports: Path, legacy: tuple[Path, Path, Path], active: str) -> None:
    if (not KEY_ID.fullmatch(active) or not state_root.is_absolute() or not exports.is_absolute() or
            any(p.is_symlink() for path in (state_root, exports) for p in (path, *path.parents))):
        raise ValueError("cloud_secret_path_invalid")
    outputs = {name: exports / name for name in ("gateway", "inference", "liveui")}
    if any(not path.is_dir() or path.is_symlink() for path in outputs.values()):
        raise ValueError("cloud_secret_volume_missing")
    selection = state_root / "cloud-secrets.json"
    targets = {"gateway": {"fingerprint-keys.json": "keyring", "inference-worker-token": "inference", "liveui-worker-token": "liveui"},
               "inference": {"worker-token": "inference"}, "liveui": {"worker-token": "liveui"}}
    existing_exports = any((outputs[role] / name).exists() or (outputs[role] / name).is_symlink() for role, files in targets.items() for name in files)
    if (selection.exists() or selection.is_symlink() or existing_exports) and not (state_root / "state").is_dir():
        raise ValueError("cloud_secret_state_missing")
    initialize(state_root)
    for path in outputs.values():
        if path.stat().st_uid != 0 or (path.stat().st_mode & 0o027 and any(path.iterdir())):
            raise ValueError("cloud_secret_permissions_invalid")
        os.chown(path, 0, 10001)
        os.chmod(path, 0o750)
    lock = state_root / ".cloud-secrets.lock"
    if lock.is_symlink():
        raise ValueError("cloud_secret_path_invalid")
    with _lock(lock):
        if selection.is_symlink() or any((outputs[role] / name).is_symlink() for role, files in targets.items() for name in files):
            raise ValueError("cloud_secret_path_invalid")
        if selection.exists():
            info = selection.stat()
            if not selection.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size > 8192:
                raise ValueError("cloud_secret_state_invalid")
            secrets = json.loads(selection.read_bytes())
            if not isinstance(secrets, dict) or set(secrets) != {"active", "keyring", "inference", "liveui"}:
                raise ValueError("cloud_secret_state_invalid")
            if secrets["active"] != active:
                raise ValueError("cloud_secret_rotation_required")
        else:
            if existing_exports:
                raise ValueError("cloud_secret_state_missing")
            provided = [path.is_dir() for path in legacy]
            identity = state_root / "postgres-identity.json"
            if (identity.is_symlink() or not identity.is_file() or identity.stat().st_uid != 0 or
                    identity.stat().st_mode & 0o777 != 0o600 or identity.stat().st_size > 8192):
                raise ValueError("cloud_secret_database_identity_unavailable")
            database = json.loads(identity.read_bytes())
            if not isinstance(database, dict):
                raise ValueError("cloud_secret_database_identity_unavailable")
            if (any(provided) or database.get("existingData", True) is not False) and not all(provided):
                raise ValueError("cloud_secret_legacy_required")
            if all(provided):
                cloud, inference, liveui = legacy
                infer_token = _file(cloud, "inference-worker-token")
                liveui_token = _file(cloud, "liveui-worker-token")
                if infer_token != _file(inference, "worker-token") or liveui_token != _file(liveui, "worker-token"):
                    raise ValueError("cloud_secret_legacy_mismatch")
                keyring = _file(cloud, "fingerprint-keys.json")
            else:
                material = (state_root / "state/secrets/fingerprint-hmac-key").read_text(encoding="ascii")
                seed = base64.urlsafe_b64decode(material + "=")
                derive = lambda label: hmac.new(seed, label.encode("ascii"), hashlib.sha256).digest()
                infer_token = base64.urlsafe_b64encode(derive("openconnect-inference-token-v1")).decode("ascii").rstrip("=")
                liveui_token = base64.urlsafe_b64encode(derive("openconnect-liveui-token-v1")).decode("ascii").rstrip("=")
                keyring = active + ":" + base64.b64encode(derive("openconnect-request-fingerprint-v1")).decode("ascii")
            secrets = {"active": active, "keyring": keyring, "inference": infer_token, "liveui": liveui_token}
            _token(infer_token)
            _token(liveui_token)
            _keyring(keyring, active)
            if infer_token == liveui_token:
                raise ValueError("cloud_secret_conflict")
            _write(selection, json.dumps(secrets, separators=(",", ":")).encode("ascii"), 0o600, 0)
        _token(secrets["inference"])
        _token(secrets["liveui"])
        _keyring(secrets["keyring"], active)
        if secrets["inference"] == secrets["liveui"]:
            raise ValueError("cloud_secret_conflict")
        for role, files in targets.items():
            for filename, key in files.items():
                target = outputs[role] / filename
                expected = secrets[key].encode("ascii")
                if target.exists():
                    info = target.stat()
                    if (not target.is_file() or info.st_uid != 0 or info.st_gid != 10001 or
                            info.st_mode & 0o777 != 0o440 or info.st_size > 4096 or target.read_bytes() != expected):
                        raise ValueError("cloud_secret_conflict")
                else:
                    _write(target, expected, 0o440, 10001)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/exports"), (Path("/legacy/cloud"), Path("/legacy/inference"), Path("/legacy/liveui")),
                os.environ.get("CLOUD_FINGERPRINT_ACTIVE_KEY_ID", "v1"))
        print("cloud_secrets_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|cloud_secret)_[a-z_]{1,80}", code):
            code = "cloud_secret_unavailable"
        raise SystemExit(code) from None
