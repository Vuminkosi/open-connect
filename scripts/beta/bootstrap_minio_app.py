"""Select a persistent, separate MinIO application identity."""

import os
from pathlib import Path
import re

from bootstrap_minio_root import publish


if __name__ == "__main__":
    try:
        root = Path("/run/openconnect-minio-root/access-key")
        root_user = root.read_text(encoding="ascii")
        legacy_user = os.environ.get("OC_STORAGE_BOOTSTRAP_ACCESS_KEY", "")
        if legacy_user and legacy_user == root_user:
            raise ValueError("minio_app_root_identity_forbidden")
        publish(Path("/bootstrap-state"), Path("/bootstrap-minio-app"), Path("/minio-data"),
                legacy_user, os.environ.get("OC_STORAGE_BOOTSTRAP_SECRET_KEY", ""), role="app", forbidden_user=root_user)
        if (Path("/bootstrap-minio-app/access-key").read_text(encoding="ascii") == root_user):
            raise ValueError("minio_app_root_identity_forbidden")
        print("minio_app_credential_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|minio)_[a-z_]{1,80}", code):
            code = "minio_app_credential_unavailable"
        raise SystemExit(code) from None
