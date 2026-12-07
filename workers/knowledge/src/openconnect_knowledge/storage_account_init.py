"""Create or verify a scoped MinIO service account without replacing an existing one."""

from __future__ import annotations

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from urllib.parse import quote

from minio import Minio
from minio.helpers import check_bucket_name

from openconnect_knowledge.minio_resolver import storage_pool
from openconnect_knowledge.storage_init import ensure_bucket


def policy_for(buckets: list[str]) -> dict:
    if len(buckets) != 2 or len(set(buckets)) != 2:
        raise ValueError("storage_bucket_configuration_invalid")
    for bucket in buckets:
        check_bucket_name(bucket)
    names = sorted(buckets)
    return {"Version": "2012-10-17", "Statement": [
        {"Effect": "Allow", "Action": ["s3:GetBucketLocation", "s3:GetBucketVersioning"],
         "Resource": [f"arn:aws:s3:::{bucket}" for bucket in names]},
        {"Effect": "Allow", "Action": ["s3:DeleteObjectVersion", "s3:GetObject", "s3:GetObjectVersion", "s3:PutObject"],
         "Resource": [f"arn:aws:s3:::{bucket}/v1/tenants/*/documents/*" for bucket in names]},
    ]}


def attachment_policy_for(buckets: list[str]) -> dict:
    if len(buckets) != 1:
        raise ValueError("storage_bucket_configuration_invalid")
    bucket = buckets[0]
    check_bucket_name(bucket)
    return {"Version": "2012-10-17", "Statement": [
        {"Effect": "Allow", "Action": ["s3:GetBucketLocation", "s3:GetBucketVersioning", "s3:ListBucket"],
         "Resource": [f"arn:aws:s3:::{bucket}"]},
        {"Effect": "Allow", "Action": ["s3:DeleteObjectVersion", "s3:GetObject", "s3:GetObjectVersion", "s3:PutObject"],
         "Resource": [f"arn:aws:s3:::{bucket}/v1/tenants/*/applications/*/attachments/*"]},
    ]}


def _canonical_policy(value: object) -> tuple:
    if not isinstance(value, dict) or set(value) != {"Version", "Statement"} or value["Version"] != "2012-10-17":
        raise ValueError("storage_account_policy_conflict")
    statements = value["Statement"]
    if not isinstance(statements, list):
        raise ValueError("storage_account_policy_conflict")
    result = []
    for statement in statements:
        if not isinstance(statement, dict) or set(statement) - {"Sid", "Effect", "Action", "Resource", "Condition"}:
            raise ValueError("storage_account_policy_conflict")
        if statement.get("Sid", "") or statement.get("Condition", {}) or statement.get("Effect") != "Allow":
            raise ValueError("storage_account_policy_conflict")
        actions, resources = statement.get("Action"), statement.get("Resource")
        if (not isinstance(actions, list) or not isinstance(resources, list) or
                any(not isinstance(item, str) for item in actions + resources) or
                len(actions) != len(set(actions)) or len(resources) != len(set(resources))):
            raise ValueError("storage_account_policy_conflict")
        result.append((tuple(sorted(actions)), tuple(sorted(resources))))
    return tuple(sorted(result))


def _read(path: str) -> str:
    file = Path(path)
    if not file.is_absolute() or not file.is_file():
        raise ValueError("storage_credential_unavailable")
    with file.open("rb") as stream:
        value = stream.read(129)
    if not 3 <= len(value) <= 128 or any(byte < 33 or byte > 126 for byte in value):
        raise ValueError("storage_credential_invalid")
    return value.decode("ascii")


def _mc(args: list[str], environment: dict[str, str]) -> list[dict]:
    result = subprocess.run(["/usr/local/bin/mc", "--json", *args], env=environment,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=60, check=False)
    if result.returncode != 0 or len(result.stdout) > 1048576:
        raise ValueError("storage_admin_unavailable")
    values = [json.loads(line) for line in result.stdout.splitlines() if line.strip()]
    if any(not isinstance(value, dict) or value.get("status") != "success" for value in values):
        raise ValueError("storage_admin_invalid_response")
    return values


def initialize(endpoint: str, ca_file: str, root_user: str, root_secret: str,
               app_user: str, app_secret: str, buckets: list[str], *, profile: str = "documents") -> None:
    if (not endpoint or any(char in endpoint for char in "/@") or "://" in endpoint or
            root_user == app_user or root_secret == app_secret):
        raise ValueError("storage_identity_invalid")
    if profile == "documents":
        policy = policy_for(buckets)
    elif profile == "attachments":
        policy = attachment_policy_for(buckets)
    else:
        raise ValueError("storage_identity_invalid")
    pool = storage_pool(tls=True, ca_file=ca_file)
    administrator = Minio(endpoint, access_key=root_user, secret_key=root_secret, secure=True, http_client=pool)
    for bucket in buckets:
        ensure_bucket(administrator, bucket)
    with tempfile.TemporaryDirectory(prefix="openconnect-minio-") as directory:
        env = {"PATH": os.environ.get("PATH", "/usr/local/bin:/usr/bin:/bin"),
               "HOME": directory, "SSL_CERT_FILE": ca_file,
               "MC_HOST_openconnect": f"https://{quote(root_user, safe='')}:{quote(root_secret, safe='')}@{endpoint}"}
        accounts = _mc(["admin", "user", "svcacct", "ls", "openconnect/", root_user], env)
        if not any(item.get("accessKey") == app_user for item in accounts):
            path = Path(directory) / "policy.json"
            path.write_text(json.dumps(policy, separators=(",", ":")), encoding="ascii")
            _mc(["admin", "user", "svcacct", "add", "openconnect/", root_user,
                 "--access-key", app_user, "--secret-key", app_secret, "--policy", str(path)], env)
        info = _mc(["admin", "user", "svcacct", "info", "openconnect/", app_user], env)
        # Upgrade only the exact previously issued attachment policy. Any other
        # policy drift remains an error rather than granting broader permissions.
        if profile == "attachments" and len(info) == 1:
            legacy = attachment_policy_for(buckets)
            legacy["Statement"][0]["Action"].remove("s3:ListBucket")
            existing = info[0]
            if (existing.get("accessKey") == app_user and existing.get("parentUser") == root_user and
                    existing.get("accountStatus") in {"on", "enabled"} and not existing.get("impliedPolicy", False) and
                    _canonical_policy(existing.get("policy")) == _canonical_policy(legacy)):
                path = Path(directory) / "policy.json"
                path.write_text(json.dumps(policy, separators=(",", ":")), encoding="ascii")
                _mc(["admin", "user", "svcacct", "edit", "openconnect/", app_user, "--policy", str(path)], env)
                info = _mc(["admin", "user", "svcacct", "info", "openconnect/", app_user], env)
        if (len(info) != 1 or info[0].get("accessKey") != app_user or info[0].get("parentUser") != root_user or
                info[0].get("accountStatus") not in {"on", "enabled"} or info[0].get("impliedPolicy", False) or
                _canonical_policy(info[0].get("policy")) != _canonical_policy(policy)):
            raise ValueError("storage_account_policy_conflict")
    application = Minio(endpoint, access_key=app_user, secret_key=app_secret, secure=True, http_client=pool)
    for bucket in buckets:
        if application.get_bucket_versioning(bucket).status != "Enabled":
            raise ValueError("storage_account_verification_failed")


def main() -> int:
    try:
        profile = os.environ.get("OC_STORAGE_PROFILE", "documents")
        if profile == "attachments":
            bucket = os.environ["OC_MESSAGING_ATTACHMENT_BUCKET"]
            if bucket in {os.environ.get("OC_DOCUMENT_QUARANTINE_BUCKET"), os.environ.get("OC_DOCUMENT_RESULTS_BUCKET")}:
                raise ValueError("storage_bucket_configuration_invalid")
            buckets = [bucket]
        elif profile == "documents":
            buckets = [os.environ["OC_DOCUMENT_QUARANTINE_BUCKET"], os.environ["OC_DOCUMENT_RESULTS_BUCKET"]]
        else:
            raise ValueError("storage_identity_invalid")
        initialize(os.environ["OC_STORAGE_BOOTSTRAP_ENDPOINT"], os.environ["OC_STORAGE_BOOTSTRAP_CA_FILE"],
                   _read(os.environ["OC_MINIO_ROOT_ACCESS_FILE"]), _read(os.environ["OC_MINIO_ROOT_SECRET_FILE"]),
                   _read(os.environ["OC_MINIO_APP_ACCESS_FILE"]), _read(os.environ["OC_MINIO_APP_SECRET_FILE"]),
                   buckets, profile=profile)
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"storage_[a-z_]{1,80}", code):
            code = "storage_account_initialization_failed"
        print(code, file=sys.stderr)
        return 1
    print("storage_account_verified")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
