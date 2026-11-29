"""Startup-only loading of an operator-approved Cloud inference model."""
from __future__ import annotations

import os
import re
import hashlib
from pathlib import Path

from openconnect_inference.cloud_api import cloud_enabled, configured_client
from openconnect_inference.cloud_llama_runtime import CloudLlamaRuntime, load_verified_runtime
from openconnect_inference.cloud_meta_runtime import MetaRuntime
from openconnect_inference.cloud_execution import _json


def load_cloud_runtime() -> CloudLlamaRuntime | MetaRuntime | None:
    """Never download a model or expose configuration errors to callers."""
    if (not cloud_enabled() or os.environ.get("OC_WORKER_ENGINE", "real").lower() != "real" or
            os.environ.get("OPENCONNECT_FAKE_ENGINE", "0").lower() not in {"0", "false"} or configured_client() is None):
        return None
    try:
        provider = os.environ.get("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", "local-gguf")
        if provider == "meta-model-api":
            key_path = Path(os.environ["OPENCONNECT_CLOUD_META_API_KEY_FILE"])
            proxy_key_path = Path(os.environ["OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE"])
            manifest_path = Path(os.environ["OPENCONNECT_CLOUD_META_CONTRACT_FILE"])
            if (not key_path.is_absolute() or not proxy_key_path.is_absolute() or not manifest_path.is_absolute() or
                    os.environ.get("OPENCONNECT_CLOUD_CONTRACT_VERSION") != "meta-contract-v1" or
                    os.environ.get("OPENCONNECT_CLOUD_MODEL_ID") != "muse-spark-1.3"):
                return None
            with key_path.open("rb") as source:
                key = source.read(4097)
            if len(key) > 4096:
                return None
            key_value = key.decode("ascii").rstrip("\r\n")
            with proxy_key_path.open("rb") as source:
                proxy_key = source.read(131)
            if len(proxy_key) > 130:
                return None
            proxy_token = proxy_key.decode("ascii").rstrip("\r\n")
            digest = os.environ["OPENCONNECT_CLOUD_MODEL_DIGEST"]
            if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
                return None
            with manifest_path.open("rb") as source:
                manifest_bytes = source.read(4097)
            if len(manifest_bytes) > 4096 or "sha256:" + hashlib.sha256(manifest_bytes).hexdigest() != digest:
                return None
            manifest = _json(manifest_bytes)
            if manifest != {"schemaVersion": "openconnect.cloud.meta-contract/v1", "provider": "meta-model-api",
                            "origin": "https://api.meta.ai/v1", "modelId": "muse-spark-1.3",
                            "modelRevision": os.environ["OPENCONNECT_CLOUD_MODEL_REVISION"], "contextWindow": 1048576}:
                return None
            return MetaRuntime(origin=os.environ["OPENCONNECT_CLOUD_META_ORIGIN"], api_key=key_value,
                               model_id="muse-spark-1.3", model_revision=os.environ["OPENCONNECT_CLOUD_MODEL_REVISION"],
                               model_digest=digest, input_bound=1048576, timeout_seconds=30, proxy_token=proxy_token)
        if provider != "local-gguf" or os.environ.get("OPENCONNECT_CLOUD_MODEL_FORMAT", "") != "chatml":
            return None
        return load_verified_runtime(
            Path(os.environ["OPENCONNECT_CLOUD_MODEL_PATH"]), os.environ["OPENCONNECT_CLOUD_MODEL_ID"],
            os.environ["OPENCONNECT_CLOUD_MODEL_REVISION"], os.environ["OPENCONNECT_CLOUD_MODEL_DIGEST"],
            int(os.environ.get("OPENCONNECT_CLOUD_MODEL_CONTEXT_TOKENS", "4096")),
            int(os.environ.get("OPENCONNECT_CLOUD_MODEL_THREADS", "2")),
            license_accepted=os.environ.get("OPENCONNECT_CLOUD_MODEL_LICENSE_ACCEPTED", "false").lower() == "true",
            artifact_reviewed=os.environ.get("OPENCONNECT_CLOUD_MODEL_ARTIFACT_REVIEWED", "false").lower() == "true")
    except Exception:
        return None
