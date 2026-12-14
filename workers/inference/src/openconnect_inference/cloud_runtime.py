"""Startup-only loading of an operator-approved Cloud inference model.

Meta-first defaults:
- Default provider: ``meta-model-api``
- Default model: ``muse-spark-1.3-contributor`` (also accepts ``muse-spark-1.3``)
- Default origin: ``https://api.meta.ai/v1``
- Local GGUF fallback is DISABLED by default (``OPENCONNECT_CLOUD_LOCAL_FALLBACK_ENABLED=false``)
  so Meta-only startups never download or load GGUF models.
- ``llama.cpp`` / GGUF remains available as an explicitly configured fallback
  (``OPENCONNECT_CLOUD_LOCAL_FALLBACK_ENABLED=true`` and
  ``OPENCONNECT_CLOUD_FALLBACK_PROVIDER=local-gguf``) or explicit primary
  (``OPENCONNECT_CLOUD_INFERENCE_PROVIDER=local-gguf``) with verified GGUF assets.
"""
from __future__ import annotations

import hashlib
import os
import re
from pathlib import Path

from openconnect_inference.cloud_api import cloud_enabled, configured_client
from openconnect_inference.cloud_execution import _json
from openconnect_inference.cloud_llama_runtime import CloudLlamaRuntime, load_verified_runtime
from openconnect_inference.cloud_meta_runtime import MetaRuntime
from openconnect_inference.provider_failover import FailoverRuntime

DEFAULT_CLOUD_INFERENCE_PROVIDER = "meta-model-api"
DEFAULT_CLOUD_META_MODEL_ID = "muse-spark-1.3-contributor"
DEFAULT_CLOUD_META_ORIGIN = "https://api.meta.ai/v1"
APPROVED_META_MODELS = frozenset({"muse-spark-1.3-contributor", "muse-spark-1.3"})


def _read_secret_file(raw_path: str, max_bytes: int) -> str | None:
    path = Path(raw_path)
    if not path.is_absolute():
        return None
    with path.open("rb") as source:
        raw = source.read(max_bytes + 1)
    if len(raw) > max_bytes:
        return None
    value = raw.decode("ascii").rstrip("\r\n")
    if not value or any(ch.isspace() or ord(ch) < 33 or ord(ch) > 126 for ch in value):
        return None
    return value


def _read_meta_api_key() -> str | None:
    """Read Meta API key from mounted secret file (preferred) or OpenConnect__ApiKey alias."""
    key_file = os.environ.get("OPENCONNECT_CLOUD_META_API_KEY_FILE")
    if key_file is not None:
        return _read_secret_file(key_file, 4096)
    alias_key = os.environ.get("OpenConnect__ApiKey")
    if not alias_key or len(alias_key) > 4096:
        return None
    if any(ch.isspace() or ord(ch) < 33 or ord(ch) > 126 for ch in alias_key):
        return None
    return alias_key


def _load_local_gguf_runtime() -> CloudLlamaRuntime | None:
    if os.environ.get("OPENCONNECT_CLOUD_MODEL_FORMAT", "") != "chatml":
        return None
    return load_verified_runtime(
        Path(os.environ["OPENCONNECT_CLOUD_MODEL_PATH"]),
        os.environ["OPENCONNECT_CLOUD_MODEL_ID"],
        os.environ["OPENCONNECT_CLOUD_MODEL_REVISION"],
        os.environ["OPENCONNECT_CLOUD_MODEL_DIGEST"],
        int(os.environ.get("OPENCONNECT_CLOUD_MODEL_CONTEXT_TOKENS", "4096")),
        int(os.environ.get("OPENCONNECT_CLOUD_MODEL_THREADS", "2")),
        license_accepted=os.environ.get("OPENCONNECT_CLOUD_MODEL_LICENSE_ACCEPTED", "false").lower() == "true",
        artifact_reviewed=os.environ.get("OPENCONNECT_CLOUD_MODEL_ARTIFACT_REVIEWED", "false").lower() == "true",
    )


def _load_local_fallback_gguf_runtime() -> CloudLlamaRuntime | None:
    """Load an explicitly configured verified GGUF fallback runtime."""
    fmt = os.environ.get(
        "OPENCONNECT_CLOUD_FALLBACK_MODEL_FORMAT",
        os.environ.get("OPENCONNECT_CLOUD_MODEL_FORMAT", ""),
    )
    if fmt != "chatml":
        return None
    model_path = os.environ.get(
        "OPENCONNECT_CLOUD_FALLBACK_MODEL_PATH",
        os.environ.get("OPENCONNECT_CLOUD_MODEL_PATH", ""),
    )
    model_id = os.environ.get(
        "OPENCONNECT_CLOUD_FALLBACK_MODEL_ID",
        os.environ.get("OPENCONNECT_CLOUD_MODEL_ID", DEFAULT_CLOUD_META_MODEL_ID),
    )
    model_revision = os.environ.get(
        "OPENCONNECT_CLOUD_FALLBACK_MODEL_REVISION",
        os.environ.get("OPENCONNECT_CLOUD_MODEL_REVISION", ""),
    )
    model_digest = os.environ.get(
        "OPENCONNECT_CLOUD_FALLBACK_MODEL_DIGEST",
        os.environ.get("OPENCONNECT_CLOUD_MODEL_DIGEST", ""),
    )
    if not model_path or not model_revision or not model_digest:
        return None
    return load_verified_runtime(
        Path(model_path),
        model_id,
        model_revision,
        model_digest,
        int(os.environ.get("OPENCONNECT_CLOUD_MODEL_CONTEXT_TOKENS", "4096")),
        int(os.environ.get("OPENCONNECT_CLOUD_MODEL_THREADS", "2")),
        license_accepted=os.environ.get("OPENCONNECT_CLOUD_MODEL_LICENSE_ACCEPTED", "false").lower() == "true",
        artifact_reviewed=os.environ.get("OPENCONNECT_CLOUD_MODEL_ARTIFACT_REVIEWED", "false").lower() == "true",
    )


def load_cloud_runtime() -> CloudLlamaRuntime | MetaRuntime | FailoverRuntime | None:
    """Never download a model or expose configuration errors to callers."""
    if (
        not cloud_enabled()
        or os.environ.get("OC_WORKER_ENGINE", "real").lower() != "real"
        or os.environ.get("OPENCONNECT_FAKE_ENGINE", "0").lower() not in {"0", "false"}
        or configured_client() is None
    ):
        return None
    try:
        provider = os.environ.get(
            "OPENCONNECT_CLOUD_INFERENCE_PROVIDER", DEFAULT_CLOUD_INFERENCE_PROVIDER
        )
        if provider == "meta-model-api":
            model_id = (
                os.environ.get("OPENCONNECT_CLOUD_MODEL_ID")
                or os.environ.get("OpenConnect__ReasoningModel")
                or DEFAULT_CLOUD_META_MODEL_ID
            )
            origin = (
                os.environ.get("OPENCONNECT_CLOUD_META_ORIGIN")
                or os.environ.get("OpenConnect__ApiUrl")
                or DEFAULT_CLOUD_META_ORIGIN
            )
            proxy_key_raw = os.environ.get("OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE")
            manifest_raw = os.environ.get("OPENCONNECT_CLOUD_META_CONTRACT_FILE")
            if (
                not proxy_key_raw
                or not manifest_raw
                or os.environ.get("OPENCONNECT_CLOUD_CONTRACT_VERSION") != "meta-contract-v1"
                or model_id not in APPROVED_META_MODELS
            ):
                return None
            key_value = _read_meta_api_key()
            if key_value is None:
                return None
            proxy_token = _read_secret_file(proxy_key_raw, 130)
            if proxy_token is None:
                return None
            manifest_path = Path(manifest_raw)
            if not manifest_path.is_absolute():
                return None
            digest = os.environ["OPENCONNECT_CLOUD_MODEL_DIGEST"]
            if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
                return None
            with manifest_path.open("rb") as source:
                manifest_bytes = source.read(4097)
            if (
                len(manifest_bytes) > 4096
                or "sha256:" + hashlib.sha256(manifest_bytes).hexdigest() != digest
            ):
                return None
            manifest = _json(manifest_bytes)
            if manifest != {
                "schemaVersion": "openconnect.cloud.meta-contract/v1",
                "provider": "meta-model-api",
                "origin": DEFAULT_CLOUD_META_ORIGIN,
                "modelId": model_id,
                "modelRevision": os.environ["OPENCONNECT_CLOUD_MODEL_REVISION"],
                "contextWindow": 1048576,
            }:
                return None
            meta_runtime = MetaRuntime(
                origin=origin,
                api_key=key_value,
                model_id=model_id,
                model_revision=os.environ["OPENCONNECT_CLOUD_MODEL_REVISION"],
                model_digest=digest,
                input_bound=1048576,
                timeout_seconds=30,
                proxy_token=proxy_token,
            )
            local_fallback_enabled = (
                os.environ.get("OPENCONNECT_CLOUD_LOCAL_FALLBACK_ENABLED", "false").lower() == "true"
            )
            fallback_provider = os.environ.get("OPENCONNECT_CLOUD_FALLBACK_PROVIDER", "").strip()
            if not local_fallback_enabled:
                return meta_runtime
            if fallback_provider != "local-gguf":
                meta_runtime.close()
                return None
            local_runtime = _load_local_fallback_gguf_runtime()
            if local_runtime is None:
                meta_runtime.close()
                return None
            max_retries = int(os.environ.get("OPENCONNECT_CLOUD_FAILOVER_MAX_RETRIES", "1"))
            return FailoverRuntime(
                primary_name="meta-model-api",
                primary_runtime=meta_runtime,
                fallbacks=[("local-gguf", local_runtime)],
                fallback_enabled=True,
                max_retries_per_provider=max_retries,
            )
        if provider != "local-gguf":
            return None
        return _load_local_gguf_runtime()
    except Exception:
        return None
