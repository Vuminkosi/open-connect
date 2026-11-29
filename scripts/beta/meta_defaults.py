"""Apply release-pinned Meta contract defaults before starting a service."""

import hashlib
import json
import os
from pathlib import Path
import sys


CONTRACT_SHA256 = "e1506b61c2f061955539d8af0e45e85150ac8ec63069ce2f82e2808a59b63ffc"
CONTRACT_REVISION = "provider-managed-unversioned"
MODEL = "muse-spark-1.3-contributor"


def _unique(pairs):
    value = {}
    for key, item in pairs:
        if key in value:
            raise ValueError("provider_metadata_invalid")
        value[key] = item
    return value


def apply(environment: dict[str, str]) -> dict[str, str]:
    result = dict(environment)
    worker = "OPENCONNECT_CLOUD_INFERENCE_PROVIDER" in result
    provider = result.get("OPENCONNECT_CLOUD_INFERENCE_PROVIDER" if worker else "CLOUD_INFERENCE_PROVIDER", "")
    model_key = "OPENCONNECT_CLOUD_MODEL_ID" if worker else "CLOUD_INFERENCE_MODEL_ID"
    if provider != "meta-model-api" or result.get(model_key) != MODEL:
        return result
    path = Path(result.get("OPENCONNECT_META_RELEASE_CONTRACT_FILE", ""))
    if not path.is_absolute() or not path.is_file():
        raise ValueError("provider_metadata_unavailable")
    with path.open("rb") as stream:
        data = stream.read(4097)
    if not 0 < len(data) <= 4096 or hashlib.sha256(data).hexdigest() != CONTRACT_SHA256:
        raise ValueError("provider_metadata_invalid")
    value = json.loads(data, object_pairs_hook=_unique)
    expected = {"schemaVersion": "openconnect.cloud.meta-contract/v1", "provider": "meta-model-api",
                "origin": "https://api.meta.ai/v1", "modelId": MODEL,
                "modelRevision": CONTRACT_REVISION, "contextWindow": 1048576}
    if value != expected or type(value.get("contextWindow")) is not int:
        raise ValueError("provider_metadata_invalid")
    revision_key = "OPENCONNECT_CLOUD_MODEL_REVISION" if worker else "CLOUD_INFERENCE_MODEL_REVISION"
    digest_key = "OPENCONNECT_CLOUD_MODEL_DIGEST" if worker else "CLOUD_INFERENCE_MODEL_DIGEST"
    if result.get(revision_key) in (None, "", "REQUIRED_APPROVED_META_CONTRACT_REVISION"):
        result[revision_key] = CONTRACT_REVISION
    if result.get(digest_key) in (None, "", "REQUIRED_SHA256_OF_META_CONTRACT_FILE"):
        result[digest_key] = "sha256:" + CONTRACT_SHA256
    return result


if __name__ == "__main__":
    try:
        if len(sys.argv) < 2:
            raise ValueError("provider_metadata_unavailable")
        environment = apply(dict(os.environ))
        os.execvpe(sys.argv[1], sys.argv[1:], environment)
    except (ValueError, OSError, UnicodeError, json.JSONDecodeError):
        raise SystemExit("provider_metadata_unavailable") from None
