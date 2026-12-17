"""Persist the outbox supervisor lease scope without replacing an existing identity."""

import json
import os
from pathlib import Path
import re
import tempfile
import uuid

from bootstrap_state import _lock, _sync_directory, initialize

ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"
ULID = re.compile(r"[0-7][0-9A-HJKMNP-TV-Z]{25}")


def _valid(value: str) -> bool:
    return bool(ULID.fullmatch(value)) and value != "0" * 26


def _encode(value: str) -> str:
    parsed = uuid.UUID(value)
    if str(parsed) != value or parsed.int == 0:
        raise ValueError("outbox_identity_invalid")
    number = parsed.int
    result = []
    for _ in range(26):
        result.append(ALPHABET[number & 31])
        number >>= 5
    return "".join(reversed(result))


def _publish_file(path: Path, data: bytes, mode: int, *, replace: bool = False) -> None:
    if path.is_symlink():
        raise ValueError("outbox_identity_invalid")
    if path.exists():
        info = path.stat()
        if not path.is_file():
            raise ValueError("outbox_identity_conflict")
        if (info.st_uid == 0 and info.st_mode & 0o777 == mode and
                info.st_size == len(data) and path.read_bytes() == data):
            return
        if not replace:
            raise ValueError("outbox_identity_conflict")
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".outbox-staging-", delete=False) as stream:
            temporary = Path(stream.name)
            os.fchmod(stream.fileno(), mode)
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        if replace:
            os.replace(temporary, path)
            temporary = None
        else:
            os.link(temporary, path)
        _sync_directory(path.parent)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def publish(root: Path, output: Path, override: str = "") -> None:
    if (not root.is_absolute() or not output.is_absolute() or
            any(path.is_symlink() for path in (root, *root.parents, output, *output.parents))):
        raise ValueError("outbox_path_invalid")
    if override and not _valid(override):
        raise ValueError("outbox_identity_invalid")
    selected = root / "outbox-supervisor-ulid"
    marker = root / ".outbox-identity-initialized"
    exported = output / "tenant-ulid"
    if (selected.exists() or selected.is_symlink()) and not (root / "state").is_dir():
        raise ValueError("outbox_state_missing")
    initialize(root)
    output.mkdir(mode=0o755, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0 or output.stat().st_mode & 0o022:
        raise ValueError("outbox_output_invalid")
    lock = root / ".outbox.lock"
    if lock.is_symlink():
        raise ValueError("outbox_path_invalid")
    with _lock(lock):
        if selected.is_symlink() or exported.is_symlink() or marker.is_symlink():
            raise ValueError("outbox_identity_invalid")
        if selected.exists():
            info = selected.stat()
            if not selected.is_file() or info.st_uid != 0 or info.st_mode & 0o777 != 0o600 or info.st_size != 26:
                raise ValueError("outbox_state_invalid")
            value = selected.read_text(encoding="ascii")
            if not _valid(value) or (override and override != value):
                raise ValueError("outbox_identity_conflict")
        else:
            if marker.exists():
                raise ValueError("outbox_state_missing")
            database_path = root / "postgres-identity.json"
            if (database_path.is_symlink() or not database_path.is_file() or
                    database_path.stat().st_uid != 0 or database_path.stat().st_mode & 0o777 != 0o600 or
                    database_path.stat().st_size > 8192):
                raise ValueError("outbox_database_identity_unavailable")
            database = json.loads(database_path.read_bytes())
            generation = root / "state/outbox-generation-allowed"
            eligible = (database.get("existingData") is False and generation.is_file() and not generation.is_symlink()
                        and generation.read_bytes() == b"openconnect-outbox-generation-v1\n")
            if not override and not eligible:
                raise ValueError("outbox_legacy_identity_required")
            identity = json.loads((root / "state/identity.json").read_bytes())
            value = override or _encode(identity["supervisor-tenant"])
            _publish_file(selected, value.encode("ascii"), 0o600)
        _publish_file(marker, b"openconnect-outbox-identity-v1\n", 0o600)
        _publish_file(exported, value.encode("ascii"), 0o644, replace=True)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/bootstrap-outbox"), os.environ.get("OC_BETA_OUTBOX_SUPERVISOR_TENANT", ""))
        print("outbox_identity_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|outbox)_[a-z_]{1,80}", code):
            code = "outbox_identity_unavailable"
        raise SystemExit(code) from None
