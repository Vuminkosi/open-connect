"""Load scoped worker credentials from files and start the existing worker."""

import os
from pathlib import Path
import re
import sys


def apply(environment: dict[str, str]) -> dict[str, str]:
    result = dict(environment)
    for name in ("OPENCONNECT_WORKER_TOKEN", "OPENCONNECT_SCAN_TOKEN", "OPENCONNECT_WORKER_SIGNING_KEY"):
        path = result.get(name + "_FILE")
        if path is None:
            continue
        if not Path(path).is_absolute():
            raise ValueError("worker_secret_path_invalid")
        with Path(path).open("rb") as stream:
            raw = stream.read(1025)
        if not 12 <= len(raw) <= 1024 or any(byte < 33 or byte > 126 for byte in raw):
            raise ValueError("worker_secret_invalid")
        value = raw.decode("ascii")
        if name == "OPENCONNECT_WORKER_SIGNING_KEY" and (not re.fullmatch(r"[0-9a-f]{64,256}", value) or len(value) % 2):
            raise ValueError("worker_secret_invalid")
        if result.get(name) and result[name] != value:
            raise ValueError("worker_secret_conflict")
        result[name] = value
    return result


if __name__ == "__main__":
    try:
        if len(sys.argv) < 2:
            raise ValueError("worker_secret_command_missing")
        os.execvpe(sys.argv[1], sys.argv[1:], apply(dict(os.environ)))
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"worker_secret_[a-z_]{1,80}", code):
            code = "worker_secret_unavailable"
        raise SystemExit(code) from None
