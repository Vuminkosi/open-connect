"""Publish a supplied Meta API key to a restricted worker-only volume."""

import hmac
import os
from pathlib import Path
import re
import stat
import tempfile

from bootstrap_state import _lock, _sync_directory


def _validate_key(key: bytes) -> bytes:
    if len(key) > 4096:
        raise ValueError("meta_key_invalid")
    key = key.rstrip(b"\r\n")
    if not key or any(byte < 33 or byte > 126 for byte in key):
        raise ValueError("meta_key_invalid")
    return key


def _read_source(source: Path) -> bytes:
    if not source.is_absolute():
        raise ValueError("meta_key_path_invalid")
    if source.is_symlink() or not source.is_file():
        raise ValueError("meta_key_path_invalid")
    with source.open("rb") as stream:
        return _validate_key(stream.read(4097))


def publish(source: Path, output: Path, group: int = 10001) -> None:
    _publish_key(_read_source(source), output, group)


def publish_configured(source: Path, output: Path, value: str, file_selected: bool, group: int = 10001) -> None:
    try:
        environment_key = _validate_key(value.encode("ascii")) if value else None
    except UnicodeEncodeError:
        raise ValueError("meta_key_invalid") from None
    file_key = _read_source(source) if file_selected else None
    if environment_key is not None and file_key is not None and not hmac.compare_digest(environment_key, file_key):
        raise ValueError("meta_key_conflict")
    key = file_key if file_key is not None else environment_key
    if key is None:
        raise ValueError("meta_key_missing")
    _publish_key(key, output, group)


def _publish_key(key: bytes, output: Path, group: int) -> None:
    if not output.is_absolute() or any(p.is_symlink() for p in (output, *output.parents)):
        raise ValueError("meta_key_path_invalid")
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0:
        raise ValueError("meta_key_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("meta_key_permissions_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = output / ".publish.lock"
    if lock.is_symlink():
        raise ValueError("meta_key_output_invalid")
    with _lock(lock):
        target = output / "api-key"
        if target.exists() or target.is_symlink():
            if target.is_symlink() or not target.is_file():
                raise ValueError("meta_key_output_invalid")
            metadata = target.stat()
            if (metadata.st_uid != 0 or metadata.st_gid != group or
                    stat.S_IMODE(metadata.st_mode) != 0o440 or metadata.st_size > 4096):
                raise ValueError("meta_key_permissions_invalid")
            if target.read_bytes() == key:
                return
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(dir=output, prefix=".key-staging-", delete=False) as stream:
                temporary = Path(stream.name)
                os.fchmod(stream.fileno(), 0o440)
                os.fchown(stream.fileno(), 0, group)
                stream.write(key)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, target)
            _sync_directory(output)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        selected = os.environ.get("OPENCONNECT_META_KEY_FILE_SELECTED", "")
        if selected not in ("", "true"):
            raise ValueError("meta_key_path_invalid")
        publish_configured(Path("/input/api-key"), Path("/bootstrap-meta-key"),
                           os.environ.pop("OPENCONNECT_META_API_KEY", ""), selected == "true")
        print("meta_key_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"meta_key_[a-z_]{1,80}", code):
            code = "meta_key_unavailable"
        raise SystemExit(code) from None
