"""Select a persistent, separate MinIO application identity."""

import os
from pathlib import Path
import re

from bootstrap_minio_root import publish


if __name__ == "__main__":
    try:
        root = Path("/run/openconnect-minio-root/access-key")
        root_user = root.read_text(encoding="ascii")
        role = os.environ.get("OC_MINIO_IDENTITY_ROLE", "app")
        if role not in {"app", "attachment"}:
            raise ValueError("minio_identity_invalid")
        forbidden = ()
        if role == "attachment":
            document_user = Path("/run/openconnect-minio-document-app/access-key").read_text(encoding="ascii")
            forbidden = (document_user,)
        legacy_user = os.environ.get("OC_STORAGE_BOOTSTRAP_ACCESS_KEY", "")
        if role == "attachment" and (legacy_user or os.environ.get("OC_STORAGE_BOOTSTRAP_SECRET_KEY", "")):
            raise ValueError("minio_identity_invalid")
        if legacy_user and legacy_user == root_user:
            raise ValueError("minio_app_root_identity_forbidden")
        publish(Path("/bootstrap-state"), Path("/bootstrap-minio-app"), Path("/minio-data"),
                legacy_user, os.environ.get("OC_STORAGE_BOOTSTRAP_SECRET_KEY", ""), role=role,
                forbidden_user=root_user, forbidden_users=forbidden)
        if (Path("/bootstrap-minio-app/access-key").read_text(encoding="ascii") == root_user):
            raise ValueError("minio_app_root_identity_forbidden")
        print("minio_app_credential_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|minio)_[a-z_]{1,80}", code):
            code = "minio_app_credential_unavailable"
        raise SystemExit(code) from None
