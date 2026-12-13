"""Publish the persistent Meta relay credential to a restricted service volume."""

import os
from pathlib import Path
import re
import tempfile

from bootstrap_state import _lock, _sync_directory, initialize


def publish(state_root: Path, output: Path, group: int = 10001) -> None:
    if not output.is_absolute() or any(p.is_symlink() for p in (output, *output.parents)):
        raise ValueError("meta_token_output_invalid")
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir():
        raise ValueError("meta_token_output_invalid")
    if output.stat().st_uid != 0:
        raise ValueError("meta_token_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("meta_token_permissions_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = output / ".publish.lock"
    if lock.is_symlink():
        raise ValueError("meta_token_lock_invalid")
    with _lock(lock):
        target = output / "proxy-token"
        if (target.exists() or target.is_symlink()) and not (state_root / "state").is_dir():
            raise ValueError("meta_token_state_missing")
        initialize(state_root)
        secret = (state_root / "state" / "secrets" / "meta-proxy-token").read_bytes()
        if not re.fullmatch(rb"[A-Za-z0-9_-]{43}", secret):
            raise ValueError("meta_token_invalid")
        if target.exists() or target.is_symlink():
            if target.is_symlink() or not target.is_file() or target.read_bytes() != secret:
                raise ValueError("meta_token_mismatch")
            if (target.stat().st_uid != 0 or target.stat().st_gid != group or
                    target.stat().st_mode & 0o777 != 0o440):
                raise ValueError("meta_token_permissions_invalid")
        else:
            temporary = None
            try:
                with tempfile.NamedTemporaryFile(dir=output, prefix=".token-staging-", delete=False) as stream:
                    temporary = Path(stream.name)
                    os.fchmod(stream.fileno(), 0o440)
                    os.fchown(stream.fileno(), 0, group)
                    stream.write(secret)
                    stream.flush()
                    os.fsync(stream.fileno())
                os.link(temporary, target)
                _sync_directory(output)
            finally:
                if temporary is not None:
                    temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        publish(Path("/bootstrap-state"), Path("/bootstrap-meta-token"))
        print("meta_token_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|meta_token)_[a-z_]{1,80}", code):
            code = "meta_token_unavailable"
        raise SystemExit(code) from None
