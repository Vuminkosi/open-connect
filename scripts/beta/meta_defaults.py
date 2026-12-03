"""Apply release-pinned Meta contract defaults before starting a service."""

import hashlib
import json
import os
from pathlib import Path
import sys


CONTRACT_SHA256 = "e1506b61c2f061955539d8af0e45e85150ac8ec63069ce2f82e2808a59b63ffc"
CONTRACT_REVISION = "provider-managed-unversioned"
MODEL = "muse-spark-1.3-contributor"
KOKORO_MODEL = "hexgrad/Kokoro-82M"
KOKORO_REVISION = "f3ff3571791e39611d31c381e3a41a3af07b4987"
KOKORO_DIGEST = "sha256:496dba118d1a58f5f3db2efc88dbdc216e0483fc89fe6e47ee1f2c53f18ad1e4"
TRANSCRIPTION_PROVIDER = "meta-model-api"
TRANSCRIPTION_MODEL = "muse-voice-transcribe-1.0"
TRANSCRIPTION_REVISION = "muse-voice-transcribe-1.0-v1"
TRANSCRIPTION_FILE_URL = "https://api.meta.ai/v1/asr/transcribe"
TRANSCRIPTION_FINGERPRINT = hashlib.sha256(
    json.dumps(
        {
            "modelId": TRANSCRIPTION_MODEL,
            "modelRevision": TRANSCRIPTION_REVISION,
            "provider": TRANSCRIPTION_PROVIDER,
            "url": TRANSCRIPTION_FILE_URL,
        },
        separators=(",", ":"),
        sort_keys=True,
    ).encode("utf-8")
).hexdigest()


def _unique(pairs):
    value = {}
    for key, item in pairs:
        if key in value:
            raise ValueError("provider_metadata_invalid")
        value[key] = item
    return value


def apply(environment: dict[str, str]) -> dict[str, str]:
    result = dict(environment)
    # The bundled Kokoro worker verifies these exact weights; never advertise a
    # different revision or digest for that worker in the deployment catalog.
    for model_key, revision_key, digest_key in (
        ("OC_KOKORO_MODEL", "OC_KOKORO_MODEL_REVISION", "OC_KOKORO_MODEL_DIGEST"),
        ("CLOUD_VOICE_MODEL_ID", "CLOUD_VOICE_MODEL_REVISION", "CLOUD_VOICE_MODEL_DIGEST"),
    ):
        if result.get(model_key) != KOKORO_MODEL:
            continue
        if result.get(revision_key) in (None, "", "REQUIRED_KOKORO_PINNED_REVISION"):
            result[revision_key] = KOKORO_REVISION
        if result.get(digest_key) in (None, "", "REQUIRED_KOKORO_ASSET_SHA256"):
            result[digest_key] = KOKORO_DIGEST
        if result[revision_key] != KOKORO_REVISION or result[digest_key] != KOKORO_DIGEST:
            raise ValueError("provider_metadata_invalid")
    if result.get("CLOUD_VOICE_SCREEN_MODEL_ID") == TRANSCRIPTION_MODEL:
        if result.get("CLOUD_VOICE_SCREEN_MODEL_REVISION") in (None, ""):
            result["CLOUD_VOICE_SCREEN_MODEL_REVISION"] = TRANSCRIPTION_REVISION
        if (
            result.get("CLOUD_VOICE_SCREEN_MODEL_REVISION") == TRANSCRIPTION_REVISION
            and result.get("CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT") in (None, "")
        ):
            result["CLOUD_VOICE_SCREEN_MODEL_FINGERPRINT"] = TRANSCRIPTION_FINGERPRINT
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
