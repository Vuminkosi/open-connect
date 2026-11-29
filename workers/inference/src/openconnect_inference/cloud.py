"""Outbound cloud leg with local fallback for the inference worker.

Naming scheme (one scheme, used consistently here and in transcription with
its own prefix): per-worker variables ``INFERENCE_CLOUD_URL``,
``INFERENCE_CLOUD_API_KEY``, ``INFERENCE_ROUTE_ORDER``,
``INFERENCE_CLOUD_TIMEOUT_MS``. A shared URL can be supplied at deploy time
via compose interpolation (``INFERENCE_CLOUD_URL: ${WORKER_CLOUD_URL:-}``);
the code reads only the per-worker names.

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

import base64
import ipaddress
import json
import logging
import os
import re
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Iterator, Mapping

from openconnect_inference.cloud_consumption import _unique_object

logger = logging.getLogger("openconnect_inference_cloud")

CLOUD_TIMEOUT_DEFAULT_MS = 5000
CLOUD_MAX_ATTEMPTS = 2  # initial attempt + one bounded retry, no sleeps
CLOUD_MAX_RESPONSE_BYTES = 1024 * 1024

CLOUD_FIRST = "cloud-first"
LOCAL_FIRST = "local-first"

PRIVACY_ZONE_ENV_VAR = "OC_PRIVACY_ZONE"
PRIVACY_ZONE_STRICT = "strict-local"


class CloudConfigError(ValueError):
    """Startup refusal: cloud misconfigured (bad URL, missing key)."""


class CloudLegFailed(RuntimeError):
    """Cloud leg failure with optional HTTP status and retryability metadata."""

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
        raise urllib.error.HTTPError(req.full_url, code, "redirect refused", headers, fp)


def _open_no_redirect(request: urllib.request.Request, timeout: float):
    # Environment proxies are not part of the approved provider destination.
    return urllib.request.build_opener(urllib.request.ProxyHandler({}), _RejectRedirect()).open(request, timeout=timeout)


_META_PROXY_ADDRESS = "meta-egress:8080"


class _ForcedMetaProxy(urllib.request.ProxyHandler):
    def __init__(self, token: str):
        if not re.fullmatch(r"[A-Za-z0-9_-]{32,128}", token):
            raise ValueError("invalid Meta egress credential")
        self._authorization = "Basic " + base64.b64encode(("openconnect:" + token).encode("ascii")).decode("ascii")
        super().__init__({"https": "http://" + _META_PROXY_ADDRESS})

    def proxy_open(self, request, proxy, protocol):
        # Do not consult NO_PROXY: the relay is a required security boundary.
        if request.type != "https" or protocol != "https":
            raise ValueError("invalid Meta egress request")
        request.add_unredirected_header("Proxy-Authorization", self._authorization)
        request.set_proxy(_META_PROXY_ADDRESS, "http")
        return None


def _open_with_meta_proxy(request: urllib.request.Request, timeout: float, token: str):
    return urllib.request.build_opener(_ForcedMetaProxy(token), _RejectRedirect()).open(request, timeout=timeout)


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
    """True only when OC_PRIVACY_ZONE is exactly ``strict-local``."""
    return _get(env, PRIVACY_ZONE_ENV_VAR) == PRIVACY_ZONE_STRICT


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


def validate_meta_origin(raw: str | None) -> str:
    """Permit only Meta's documented HTTPS API origin and chat endpoint."""
    url = validate_cloud_url(raw)
    if url is None:
        raise CloudConfigError("Meta API origin is required")
    try:
        parts = urllib.parse.urlsplit(url)
        if (parts.hostname != "api.meta.ai" or parts.port not in (None, 443) or parts.query or parts.fragment or
                parts.path.rstrip("/") not in ("/v1", "/v1/chat/completions")):
            raise CloudConfigError("Meta API origin is not approved")
    except ValueError:
        raise CloudConfigError("Meta API origin is not approved") from None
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


def meta_model_visible(*, origin: str, api_key: str, model_id: str, timeout_s: float, proxy_token: str | None = None) -> bool:
    """Check authenticated catalog visibility without transmitting inference content."""
    try:
        base = validate_meta_origin(origin)
        if not api_key or not model_id:
            return False
        base = base.rstrip("/")
        if base.endswith("/chat/completions"):
            base = base[:-len("/chat/completions")]
        request = urllib.request.Request(base + "/models", headers={
            "Authorization": f"Bearer {api_key}", "Accept": "application/json", "Cache-Control": "no-store",
        }, method="GET")
        opener = (_open_no_redirect(request, timeout=min(timeout_s, 5.0)) if proxy_token is None else
                  _open_with_meta_proxy(request, timeout=min(timeout_s, 5.0), token=proxy_token))
        with opener as response:
            if response.status != 200 or response.headers.get("Content-Encoding"):
                return False
            raw = response.read(CLOUD_MAX_RESPONSE_BYTES + 1)
        if len(raw) > CLOUD_MAX_RESPONSE_BYTES:
            return False
        value = json.loads(raw.decode("utf-8"), object_pairs_hook=_unique_object)
        return (isinstance(value, dict) and value.get("object") == "list" and isinstance(value.get("data"), list)
                and any(isinstance(model, dict) and model.get("id") == model_id for model in value["data"]))
    except (CloudConfigError, urllib.error.URLError, OSError, TimeoutError, ValueError, UnicodeError):
        return False


def _validate_tool_calls(raw: object) -> list[dict[str, object]]:
    if not isinstance(raw, list) or not raw or len(raw) > 64:
        raise CloudLegFailed("cloud leg returned invalid tool calls", retryable=False)
    validated: list[dict[str, object]] = []
    for item in raw:
        if not isinstance(item, dict):
            raise CloudLegFailed("cloud leg returned invalid tool calls", retryable=False)
        call_id = item.get("id")
        call_type = item.get("type")
        func = item.get("function")
        if (
            not isinstance(call_id, str)
            or not call_id
            or len(call_id) > 256
            or call_type != "function"
            or not isinstance(func, dict)
        ):
            raise CloudLegFailed("cloud leg returned invalid tool calls", retryable=False)
        name = func.get("name")
        arguments = func.get("arguments")
        if (
            not isinstance(name, str)
            or not name
            or len(name) > 256
            or not isinstance(arguments, str)
            or len(arguments.encode("utf-8")) > 65536
        ):
            raise CloudLegFailed("cloud leg returned invalid tool calls", retryable=False)
        validated.append({
            "id": call_id,
            "type": "function",
            "function": {"name": name, "arguments": arguments},
        })
    return validated


def parse_meta_chat_result(
    response: dict[str, object],
    max_output_tokens: int,
    *,
    allow_tools: bool = False,
) -> tuple[str, int, int, str, list[dict[str, object]] | None]:
    """Validate a Meta chat result, optional tool calls, finish reason, and provider-reported token usage."""
    choices = response.get("choices")
    usage = response.get("usage")
    if not isinstance(choices, list) or len(choices) != 1 or not isinstance(choices[0], dict):
        raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False)
    message = choices[0].get("message")
    if not isinstance(message, dict) or message.get("role", "assistant") != "assistant":
        raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False)
    output = message.get("content")
    finish_reason = choices[0].get("finish_reason")
    if finish_reason not in ("stop", "length", "content_filter", "tool_calls", "function_call"):
        raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False)

    tool_calls: list[dict[str, object]] | None = None
    if allow_tools and message.get("tool_calls"):
        tool_calls = _validate_tool_calls(message.get("tool_calls"))
        if output is None:
            output = ""
        elif not isinstance(output, str):
            raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False)
    elif (
        finish_reason in ("content_filter", "tool_calls", "function_call")
        or message.get("tool_calls")
        or message.get("function_call")
    ):
        # Filtered or unrequested tool-dependent content is not a completed text answer.
        output = ""

    # Some completed responses contain no visible text but still report billable
    # usage. Settle that usage without presenting an empty answer to the caller.
    if (
        output in (None, "")
        and finish_reason in ("length", "stop", "content_filter", "tool_calls", "function_call")
    ):
        output = ""
    elif not isinstance(output, str) or (not output and not tool_calls):
        raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False)
    try:
        if len(output.encode("utf-8")) > 131072:
            raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False)
    except UnicodeEncodeError:
        raise CloudLegFailed("cloud leg returned an invalid completion", retryable=False) from None
    if not isinstance(usage, dict):
        raise CloudLegFailed("cloud leg returned invalid usage", retryable=False)
    input_tokens = usage.get("prompt_tokens")
    output_tokens = usage.get("completion_tokens")
    total_tokens = usage.get("total_tokens")
    if (
        type(input_tokens) is not int
        or type(output_tokens) is not int
        or type(total_tokens) is not int
        or input_tokens < 0
        or output_tokens < 0
        or output_tokens > max_output_tokens
        or total_tokens != input_tokens + output_tokens
    ):
        raise CloudLegFailed("cloud leg returned invalid usage", retryable=False)
    return output, input_tokens, output_tokens, finish_reason, tool_calls


def parse_meta_chat_response(response: dict[str, object], max_output_tokens: int) -> tuple[str, int, int]:
    """Validate a Meta chat result and its provider-reported token usage."""
    output, input_tokens, output_tokens, _finish_reason, _tool_calls = parse_meta_chat_result(
        response, max_output_tokens, allow_tools=False
    )
    return output, input_tokens, output_tokens


def post_json(
    *,
    url: str,
    payload: dict[str, object],
    api_key: str,
    timeout_s: float,
    max_attempts: int = CLOUD_MAX_ATTEMPTS,
    proxy_token: str | None = None,
    expected_status: int | None = None,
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
    last_status_code: int | None = None
    if max_attempts not in (1, CLOUD_MAX_ATTEMPTS):
        raise ValueError("invalid cloud attempt limit")
    for attempt in range(1, max_attempts + 1):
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
            opener = (_open_no_redirect(request, timeout=timeout_s) if proxy_token is None else
                      _open_with_meta_proxy(request, timeout=timeout_s, token=proxy_token))
            with opener as response:
                status = response.status
                if expected_status is not None and status != expected_status:
                    raise CloudLegFailed(
                        "cloud leg returned an unexpected status",
                        status_code=status,
                        retryable=False,
                    )
                raw = response.read(CLOUD_MAX_RESPONSE_BYTES + 1)
        except urllib.error.HTTPError as exc:
            last_error = f"http-{exc.code}"
            last_status_code = exc.code
            logger.info(
                "Cloud leg attempt %d/%d host=%s timeout_s=%.1f outcome=%s",
                attempt,
                max_attempts,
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
            last_status_code = None
            logger.info(
                "Cloud leg attempt %d/%d host=%s timeout_s=%.1f outcome=%s",
                attempt,
                max_attempts,
                host,
                timeout_s,
                last_error,
            )
            continue  # transient: bounded retry, then leg failure
        logger.info(
            "Cloud leg attempt %d/%d host=%s timeout_s=%.1f outcome=http-%d",
            attempt,
            max_attempts,
            host,
            timeout_s,
            status,
        )
        if len(raw) > CLOUD_MAX_RESPONSE_BYTES:
            raise CloudLegFailed("cloud leg response exceeds the allowed size", retryable=False)
        try:
            decoded = json.loads(raw.decode("utf-8"), object_pairs_hook=_unique_object)
        except (UnicodeDecodeError, ValueError) as exc:
            raise CloudLegFailed("cloud leg returned malformed JSON", retryable=False) from exc
        if not isinstance(decoded, dict):
            raise CloudLegFailed("cloud leg returned malformed JSON", retryable=False)
        return decoded
    raise CloudLegFailed(
        f"cloud leg unreachable after retries ({last_error})",
        status_code=last_status_code,
        retryable=True,
    )


def post_sse(
    *,
    url: str,
    payload: dict[str, object],
    api_key: str,
    timeout_s: float,
    proxy_token: str | None = None,
    cancel_event: threading.Event | None = None,
    deadline_monotonic: float | None = None,
) -> Iterator[dict[str, object]]:
    """POST JSON to an OpenAI/Meta-compatible SSE endpoint and yield parsed delta chunks.

    Enforces cancellation, deadline, max response byte budget, no redirects, and
    metadata-only logging (never logs API key or payload/response contents).
    """
    body = json.dumps(payload).encode("utf-8")
    host = cloud_host(url)
    request = urllib.request.Request(
        url,
        data=body,
        headers={
            "Content-Type": "application/json",
            "Accept": "text/event-stream",
            "Cache-Control": "no-store",
            "Authorization": f"Bearer {api_key}",
        },
        method="POST",
    )

    def _aborted() -> bool:
        return (cancel_event is not None and cancel_event.is_set()) or (
            deadline_monotonic is not None and time.monotonic() >= deadline_monotonic
        )

    try:
        opener = (
            _open_no_redirect(request, timeout=timeout_s)
            if proxy_token is None
            else _open_with_meta_proxy(request, timeout=timeout_s, token=proxy_token)
        )
    except urllib.error.HTTPError as exc:
        logger.info("Cloud SSE host=%s timeout_s=%.1f outcome=http-%d", host, timeout_s, exc.code)
        retryable = exc.code == 429 or 500 <= exc.code <= 599
        raise CloudLegFailed(
            f"cloud SSE rejected with status {exc.code}",
            status_code=exc.code,
            retryable=retryable,
        ) from exc
    except (urllib.error.URLError, TimeoutError, OSError, ValueError) as exc:
        logger.info("Cloud SSE host=%s timeout_s=%.1f outcome=%s", host, timeout_s, type(exc).__name__)
        raise CloudLegFailed(
            f"cloud SSE unreachable ({type(exc).__name__})",
            retryable=True,
        ) from exc

    with opener as response:
        if response.status != 200:
            raise CloudLegFailed(
                "cloud SSE returned an unexpected status",
                status_code=response.status,
                retryable=response.status == 429 or 500 <= response.status <= 599,
            )
        total_bytes = 0
        while True:
            if _aborted():
                return
            try:
                raw_line = response.readline(CLOUD_MAX_RESPONSE_BYTES + 1)
            except (TimeoutError, OSError) as exc:
                raise CloudLegFailed(
                    f"cloud SSE interrupted ({type(exc).__name__})",
                    retryable=True,
                ) from exc
            if not raw_line:
                break
            total_bytes += len(raw_line)
            if total_bytes > CLOUD_MAX_RESPONSE_BYTES:
                raise CloudLegFailed("cloud SSE response exceeds the allowed size", retryable=False)
            if _aborted():
                return
            try:
                line = raw_line.decode("utf-8").strip()
            except UnicodeDecodeError as exc:
                raise CloudLegFailed("cloud SSE returned malformed UTF-8", retryable=False) from exc
            if not line or line.startswith(":"):
                continue
            if not line.startswith("data:"):
                continue
            data_str = line[5:].strip()
            if data_str == "[DONE]":
                break
            try:
                chunk = json.loads(data_str, object_pairs_hook=_unique_object)
            except ValueError as exc:
                raise CloudLegFailed("cloud SSE returned malformed JSON", retryable=False) from exc
            if not isinstance(chunk, dict):
                raise CloudLegFailed("cloud SSE returned malformed JSON", retryable=False)
            yield chunk
