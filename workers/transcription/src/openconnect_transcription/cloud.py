"""Outbound cloud leg with local fallback for the transcription worker.

Naming scheme (one scheme, used consistently here and in inference with
its own prefix): per-worker variables ``TRANSCRIPTION_CLOUD_URL``,
``TRANSCRIPTION_CLOUD_API_KEY``, ``TRANSCRIPTION_ROUTE_ORDER``,
``TRANSCRIPTION_CLOUD_TIMEOUT_MS``. A shared URL can be supplied at deploy
time via compose interpolation
(``TRANSCRIPTION_CLOUD_URL: ${WORKER_CLOUD_URL:-}``); the code reads only
the per-worker names.

Semantics:
- Cloud is DISABLED by default: an empty/unset ``INFERENCE_CLOUD_URL`` means
  local-only (current behavior, unchanged).
- ``INFERENCE_ROUTE_ORDER`` accepts ``cloud-first`` (default when cloud is
  configured) or ``local-first``; anything else normalizes to ``local-first``
  with a warning (privacy-safe baseline). When cloud is not configured the
  order is irrelevant: only the local leg runs.
- A cloud leg failure (timeout, unreachable, 5xx/429, bounded to one retry)
  falls back to the other leg. Policy denials (``privacy_blocked``) are
  terminal: no fallback, typed error. All legs exhausted -> typed
  ``model_unavailable`` (never fake success).
- Privacy guardrails (defense-in-depth; the .NET host privacy policy is the
  real gate): cloud calls REQUIRE an explicit allowlisted URL (``https``
  scheme, no credentials, no localhost/loopback/link-local/unspecified
  literal IP; other hostnames/IPs are accepted and the host firewall remains
  authoritative), validated at startup -- invalid URLs fail closed. When
  ``OC_PRIVACY_ZONE=strict-local`` the cloud leg is disabled entirely: any
  cloud attempt returns terminal 503 ``privacy_blocked`` and only the local
  leg may serve.
- Secrets: the cloud API key travels only as an outbound Bearer header. It is
  never logged, never echoed in errors/capabilities/readiness. A configured
  cloud URL without a key fails closed at startup.
"""

from __future__ import annotations

import ipaddress
import base64
import json
import logging
import os
import re
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Mapping

logger = logging.getLogger("openconnect_transcription_cloud")


def meta_proxy_url(token: str) -> str:
    if not re.fullmatch(r"[A-Za-z0-9_-]{32,128}", token):
        raise ValueError("invalid Meta egress credential")
    return f"http://openconnect:{token}@meta-egress:8080"


class _ForcedMetaProxy(urllib.request.ProxyHandler):
    def __init__(self, token: str) -> None:
        meta_proxy_url(token)
        self._authorization = "Basic " + base64.b64encode(f"openconnect:{token}".encode()).decode()
        super().__init__({"https": "http://meta-egress:8080"})

    def proxy_open(self, request, proxy, protocol):
        if protocol != "https" or urllib.parse.urlsplit(request.full_url).hostname != "api.meta.ai":
            raise ValueError("invalid Meta egress request")
        request.add_unredirected_header("Proxy-Authorization", self._authorization)
        request.set_proxy("meta-egress:8080", "http")
        return None

CLOUD_TIMEOUT_DEFAULT_MS = 5000
CLOUD_MAX_ATTEMPTS = 2  # initial attempt + one bounded retry, no sleeps

CLOUD_FIRST = "cloud-first"
LOCAL_FIRST = "local-first"

PRIVACY_ZONE_ENV_VAR = "OC_PRIVACY_ZONE"
PRIVACY_ZONE_STRICT = "strict-local"
PRIVACY_ZONES_LOCAL_ONLY = frozenset({"strict-local", "local-only"})


class CloudConfigError(ValueError):
    """Startup refusal: cloud misconfigured (bad URL, missing key)."""


class CloudLegFailed(RuntimeError):
    """Cloud leg failure carrying HTTP status and retryability metadata."""

    def __init__(
        self,
        message: str,
        *,
        status_code: int | None = None,
        retryable: bool = True,
    ) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.retryable = retryable


class _RejectRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class CloudPolicyDenied(RuntimeError):
    """Terminal policy denial: do NOT fall back, return the typed error."""

    def __init__(self, code: str) -> None:
        super().__init__(code)
        self.code = code


def _get(env: Mapping[str, str] | None, name: str) -> str | None:
    if env is not None:
        return env.get(name)
    return os.environ.get(name)


def privacy_zone_strict(env: Mapping[str, str] | None = None) -> bool:
    """True when OC_PRIVACY_ZONE is ``strict-local`` or ``local-only``."""
    raw = (_get(env, PRIVACY_ZONE_ENV_VAR) or "").strip()
    return raw in PRIVACY_ZONES_LOCAL_ONLY


def validate_cloud_url(raw: str | None) -> str | None:
    """Allowlist a cloud endpoint URL, or None when unconfigured.

    Raises CloudConfigError for anything that is set but not allowlisted.
    """
    if raw is None or raw.strip() == "":
        return None
    url = raw.strip()
    try:
        parts = urllib.parse.urlsplit(url)
    except ValueError as exc:
        raise CloudConfigError(f"cloud URL is not a valid URL: {exc}") from exc
    if parts.scheme.lower() != "https":
        raise CloudConfigError("cloud URL must use the https scheme")
    if parts.username or parts.password or "@" in parts.netloc:
        raise CloudConfigError("cloud URL must not embed credentials")
    host = parts.hostname
    if not host:
        raise CloudConfigError("cloud URL must include a host")
    if host.lower() in ("localhost",):
        raise CloudConfigError("cloud URL must not target localhost")
    try:
        ip = ipaddress.ip_address(host)
    except ValueError:
        pass  # DNS name: host firewall/allowlist remains authoritative.
    else:
        if ip.is_loopback or ip.is_link_local or ip.is_unspecified:
            raise CloudConfigError("cloud URL must not target loopback/link-local/unspecified IPs")
    return url


def resolve_route_order(raw: str | None, *, cloud_configured: bool) -> str:
    """Normalize the route order. Invalid values fall back to local-first."""
    value = (raw or "").strip().lower()
    if value in (CLOUD_FIRST, LOCAL_FIRST):
        return value
    if value not in ("",):
        logger.warning("Unknown route order %r; using %s", raw, LOCAL_FIRST)
        return LOCAL_FIRST
    return CLOUD_FIRST if cloud_configured else LOCAL_FIRST


def cloud_host(url: str) -> str:
    """Host only, for metadata logging (never log full URLs or payloads)."""
    return urllib.parse.urlsplit(url).hostname or "unknown"


def post_json(
    *,
    url: str,
    payload: dict[str, object],
    api_key: str,
    timeout_s: float,
) -> dict[str, object]:
    """POST JSON to the cloud endpoint. Never raises urllib errors outward.

    Bounded to CLOUD_MAX_ATTEMPTS attempts. Raises CloudLegFailed on timeout,
    unreachable host, 5xx/429, or malformed responses. Logs metadata only:
    host, attempt, timeout, outcome class/status -- never payload content,
    never the API key, never response bodies.
    """
    body = json.dumps(payload).encode("utf-8")
    host = cloud_host(url)
    last_error = "unknown"
    for attempt in range(1, CLOUD_MAX_ATTEMPTS + 1):
        request = urllib.request.Request(
            url,
            data=body,
            # The key travels only in this outbound header; logging below
            # records metadata only and never touches headers or payloads.
            headers={
                "Content-Type": "application/json",
                "Authorization": f"Bearer {api_key}",
            },
            method="POST",
        )
        try:
            with urllib.request.build_opener(_RejectRedirect()).open(request, timeout=timeout_s) as response:
                status = response.status
                raw = response.read()
        except urllib.error.HTTPError as exc:
            last_error = f"http-{exc.code}"
            logger.info(
                "Cloud leg attempt %d/%d host=%s timeout_s=%.1f outcome=%s",
                attempt,
                CLOUD_MAX_ATTEMPTS,
                host,
                timeout_s,
                last_error,
            )
            if exc.code == 429 or 500 <= exc.code <= 599:
                continue  # transient: bounded retry, then leg failure
            raise CloudLegFailed(
                f"cloud leg rejected with status {exc.code}",
                status_code=exc.code,
                retryable=False,
            ) from exc
        except (urllib.error.URLError, TimeoutError, OSError, ValueError) as exc:
            last_error = type(exc).__name__
            logger.info(
                "Cloud leg attempt %d/%d host=%s timeout_s=%.1f outcome=%s",
                attempt,
                CLOUD_MAX_ATTEMPTS,
                host,
                timeout_s,
                last_error,
            )
            continue  # transient: bounded retry, then leg failure
        logger.info(
            "Cloud leg attempt %d/%d host=%s timeout_s=%.1f outcome=http-%d",
            attempt,
            CLOUD_MAX_ATTEMPTS,
            host,
            timeout_s,
            status,
        )
        try:
            decoded = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise CloudLegFailed("cloud leg returned malformed JSON", retryable=True) from exc
        if not isinstance(decoded, dict):
            raise CloudLegFailed("cloud leg returned malformed JSON", retryable=True)
        return decoded
    raise CloudLegFailed(f"cloud leg unreachable after retries ({last_error})", retryable=True)


def post_multipart(
    *,
    url: str,
    fields: dict[str, str],
    file_field: str,
    filename: str,
    file_bytes: bytes,
    file_content_type: str,
    api_key: str,
    timeout_s: float,
    proxy_token: str | None = None,
) -> dict[str, object]:
    """POST an audio multipart request to the configured cloud transcription endpoint."""
    boundary = f"----OpenConnectBoundary{os.urandom(12).hex()}"
    separator = f"--{boundary}".encode()
    body = bytearray()
    for name, value in fields.items():
        body.extend(separator + b"\r\n")
        body.extend(f'Content-Disposition: form-data; name="{name}"\r\n\r\n'.encode())
        body.extend(value.encode())
        body.extend(b"\r\n")
    body.extend(separator + b"\r\n")
    body.extend(
        f'Content-Disposition: form-data; name="{file_field}"; filename="{filename}"\r\n'
        f"Content-Type: {file_content_type}\r\n\r\n".encode()
    )
    body.extend(file_bytes)
    body.extend(b"\r\n" + separator + b"--\r\n")
    headers = {
        "Content-Type": f"multipart/form-data; boundary={boundary}",
        "Authorization": f"Bearer {api_key}",
    }
    request = urllib.request.Request(
        url,
        data=bytes(body),
        headers=headers,
        method="POST",
    )
    try:
        proxy = _ForcedMetaProxy(proxy_token) if proxy_token else urllib.request.ProxyHandler({})
        with urllib.request.build_opener(proxy, _RejectRedirect()).open(request, timeout=timeout_s) as response:
            raw = response.read()
            decoded = json.loads(raw.decode("utf-8"))
    except urllib.error.HTTPError as exc:
        logger.info("Cloud multipart transcription rejected host=%s status=%d", cloud_host(url), exc.code)
        is_transient = exc.code == 429 or 500 <= exc.code <= 599
        raise CloudLegFailed(
            f"cloud multipart request rejected with status {exc.code}",
            status_code=exc.code,
            retryable=is_transient,
        ) from exc
    except (urllib.error.URLError, TimeoutError, OSError, ValueError, json.JSONDecodeError) as exc:
        logger.info("Cloud multipart transcription failed host=%s outcome=%s", cloud_host(url), type(exc).__name__)
        raise CloudLegFailed("cloud multipart request failed", retryable=True) from exc
    if not isinstance(decoded, dict):
        raise CloudLegFailed("cloud multipart response was not an object", retryable=True)
    return decoded
