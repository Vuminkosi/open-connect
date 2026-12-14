"""Meta chat adapter for the claimed inference execution boundary.

Supports buffered generation, SSE streaming deltas (with cancellation and
deadline enforcement), structured responses (`response_format`), and tool
calling (`tools`, `tool_choice`, `tool` role messages, `tool_calls`), while
maintaining strict server-side secret handling and single-settlement usage
metering.
"""
from __future__ import annotations

import re
import threading
import time
from collections.abc import Iterator
from dataclasses import dataclass

from openconnect_inference import cloud
from openconnect_inference.cloud import CloudLegFailed, CloudPolicyDenied
from openconnect_inference.cloud_execution import (
    ProviderInferenceResult,
    ProviderNotDispatched,
    ProviderUsageUnknown,
    _Payload,
)
from openconnect_inference.provider_failover import (
    CircuitBreaker,
    ProviderAuthError,
    ProviderTransientError,
)


@dataclass(frozen=True)
class MetaStreamDelta:
    """Single SSE delta emitted by Meta chat completions streaming."""

    content: str
    tool_calls: tuple[dict[str, object], ...] | None = None
    finish_reason: str | None = None
    input_tokens: int | None = None
    output_tokens: int | None = None


def _serialize_message(message: object) -> dict[str, object]:
    item: dict[str, object] = {"role": message.role, "content": message.content}  # type: ignore[attr-defined]
    tool_call_id = getattr(message, "tool_call_id", None)
    if tool_call_id is not None:
        item["tool_call_id"] = tool_call_id
    name = getattr(message, "name", None)
    if name is not None:
        item["name"] = name
    tool_calls = getattr(message, "tool_calls", None)
    if tool_calls is not None:
        item["tool_calls"] = tool_calls
    return item


class MetaPrepared:
    input_is_provider_bound = True

    def __init__(
        self,
        payload: _Payload,
        url: str,
        key: str,
        timeout: float,
        input_bound: int,
        proxy_token: str | None,
        *,
        breaker: CircuitBreaker | None = None,
    ) -> None:
        self.input_tokens = input_bound
        self._payload = payload
        self._url = url
        self._key = key
        self._timeout = timeout
        self._proxy_token = proxy_token
        self._breaker = breaker

    def _build_request_body(self, max_output_tokens: int, *, stream: bool = False) -> dict[str, object]:
        body: dict[str, object] = {
            "model": self._payload.modelId,
            "messages": [_serialize_message(message) for message in self._payload.input.messages],
            "max_completion_tokens": max_output_tokens,
            "store": False,
        }
        if self._payload.input.tools is not None:
            body["tools"] = self._payload.input.tools
        if self._payload.input.tool_choice is not None:
            body["tool_choice"] = self._payload.input.tool_choice
        if self._payload.input.response_format is not None:
            body["response_format"] = self._payload.input.response_format
        if stream:
            body["stream"] = True
            body["stream_options"] = {"include_usage": True}
        return body

    def generate(
        self,
        max_output_tokens: int,
        *,
        cancel_event: threading.Event | None = None,
        deadline_monotonic: float | None = None,
    ) -> ProviderInferenceResult:
        if (cancel_event is not None and cancel_event.is_set()) or (
            deadline_monotonic is not None and time.monotonic() >= deadline_monotonic
        ):
            raise ProviderNotDispatched("generation cancelled before provider dispatch")
        timeout = self._timeout
        if deadline_monotonic is not None:
            timeout = min(timeout, max(0.001, deadline_monotonic - time.monotonic()))
        body = self._build_request_body(max_output_tokens, stream=False)
        allow_tools = bool(self._payload.input.tools)
        try:
            result = cloud.post_json(
                url=self._url,
                payload=body,
                api_key=self._key,
                timeout_s=timeout,
                max_attempts=1,
                proxy_token=self._proxy_token,
                expected_status=200,
            )
            if result.get("model") != self._payload.modelId:
                raise ValueError("provider returned a different model")
            output, input_tokens, output_tokens, finish_reason, tool_calls = cloud.parse_meta_chat_result(
                result, max_output_tokens, allow_tools=allow_tools
            )
        except CloudPolicyDenied:
            raise
        except CloudLegFailed as exc:
            if exc.status_code in (401, 403):
                raise ProviderAuthError("provider rejected credentials", status_code=exc.status_code) from None
            # A lost connection or upstream 5xx can follow billable execution.
            # Only an explicit rate-limit rejection is safe to replay here.
            if exc.retryable and exc.status_code == 429:
                if self._breaker is not None:
                    self._breaker.record_failure(f"http-{exc.status_code}" if exc.status_code else "transient")
                raise ProviderTransientError(
                    "provider temporarily unavailable", status_code=exc.status_code
                ) from None
            if self._breaker is not None:
                self._breaker.record_failure("invalid_response")
            raise ProviderUsageUnknown("provider usage unavailable") from None
        except Exception:
            if self._breaker is not None:
                self._breaker.record_failure("provider_error")
            # A timeout or invalid response can follow a billable provider execution.
            raise ProviderUsageUnknown("provider usage unavailable") from None

        if self._breaker is not None:
            self._breaker.record_success()
        return ProviderInferenceResult(
            output=output,
            input_tokens=input_tokens,
            output_tokens=output_tokens,
            finish_reason=finish_reason,
            tool_calls=tuple(tool_calls) if tool_calls else None,
            executed_provider="meta-model-api",
            fallback_used=False,
        )

    def generate_stream(
        self,
        max_output_tokens: int,
        *,
        cancel_event: threading.Event | None = None,
        deadline_monotonic: float | None = None,
    ) -> Iterator[MetaStreamDelta]:
        """Iterate Meta SSE deltas with cooperative cancellation and deadline enforcement."""
        if (cancel_event is not None and cancel_event.is_set()) or (
            deadline_monotonic is not None and time.monotonic() >= deadline_monotonic
        ):
            raise ProviderNotDispatched("generation cancelled before provider dispatch")
        timeout = self._timeout
        if deadline_monotonic is not None:
            timeout = min(timeout, max(0.001, deadline_monotonic - time.monotonic()))
        body = self._build_request_body(max_output_tokens, stream=True)
        allow_tools = bool(self._payload.input.tools)
        saw_finish = False
        saw_usage = False

        try:
            for chunk in cloud.post_sse(
                url=self._url,
                payload=body,
                api_key=self._key,
                timeout_s=timeout,
                proxy_token=self._proxy_token,
                cancel_event=cancel_event,
                deadline_monotonic=deadline_monotonic,
            ):
                if (cancel_event is not None and cancel_event.is_set()) or (
                    deadline_monotonic is not None and time.monotonic() >= deadline_monotonic
                ):
                    return
                if chunk.get("error") is not None:
                    raise ProviderUsageUnknown("provider stream returned an error")
                chunk_model = chunk.get("model")
                if chunk_model is not None and chunk_model != self._payload.modelId:
                    raise ProviderUsageUnknown("provider returned a different model")

                input_tokens: int | None = None
                output_tokens: int | None = None
                usage = chunk.get("usage")
                if isinstance(usage, dict):
                    prompt_t = usage.get("prompt_tokens")
                    comp_t = usage.get("completion_tokens")
                    total_t = usage.get("total_tokens")
                    if (type(prompt_t) is not int or prompt_t < 0 or type(comp_t) is not int or
                            not 0 <= comp_t <= max_output_tokens or type(total_t) is not int or
                            total_t != prompt_t + comp_t):
                        raise ProviderUsageUnknown("provider stream usage is invalid")
                    input_tokens, output_tokens = prompt_t, comp_t
                    saw_usage = True
                elif usage is not None:
                    raise ProviderUsageUnknown("provider stream usage is invalid")

                choices = chunk.get("choices")
                if not isinstance(choices, list) or not choices:
                    if input_tokens is not None or output_tokens is not None:
                        yield MetaStreamDelta(
                            content="",
                            input_tokens=input_tokens,
                            output_tokens=output_tokens,
                        )
                    continue
                first = choices[0]
                if not isinstance(first, dict):
                    raise ProviderUsageUnknown("invalid SSE choice payload")
                if len(choices) != 1 or saw_finish:
                    raise ProviderUsageUnknown("provider stream choice order is invalid")
                delta = first.get("delta")
                finish_reason = first.get("finish_reason")
                if finish_reason is not None and finish_reason not in (
                    "stop",
                    "length",
                    "content_filter",
                    "tool_calls",
                    "function_call",
                ):
                    raise ProviderUsageUnknown("invalid SSE finish_reason")
                if finish_reason is not None:
                    saw_finish = True

                content = ""
                tool_calls_out: tuple[dict[str, object], ...] | None = None
                if isinstance(delta, dict):
                    raw_content = delta.get("content")
                    if isinstance(raw_content, str):
                        content = raw_content
                    raw_tools = delta.get("tool_calls")
                    if allow_tools and isinstance(raw_tools, list) and raw_tools:
                        tool_calls_out = tuple(
                            item for item in raw_tools if isinstance(item, dict)
                        ) or None

                yield MetaStreamDelta(
                    content=content,
                    tool_calls=tool_calls_out,
                    finish_reason=finish_reason if isinstance(finish_reason, str) else None,
                    input_tokens=input_tokens,
                    output_tokens=output_tokens,
                )
            if (cancel_event is not None and cancel_event.is_set()) or (
                deadline_monotonic is not None and time.monotonic() >= deadline_monotonic
            ):
                return
            if not saw_finish or not saw_usage:
                raise ProviderUsageUnknown("provider stream completion or usage is missing")
        except (ProviderNotDispatched, ProviderUsageUnknown, CloudPolicyDenied):
            raise
        except CloudLegFailed as exc:
            if exc.status_code in (401, 403):
                raise ProviderAuthError("provider rejected credentials", status_code=exc.status_code) from None
            if exc.retryable:
                if self._breaker is not None:
                    self._breaker.record_failure(f"http-{exc.status_code}" if exc.status_code else "transient")
                raise ProviderTransientError(
                    "provider temporarily unavailable", status_code=exc.status_code
                ) from None
            if self._breaker is not None:
                self._breaker.record_failure("stream_error")
            raise ProviderUsageUnknown("provider stream usage unavailable") from None
        except Exception:
            if self._breaker is not None:
                self._breaker.record_failure("stream_error")
            raise ProviderUsageUnknown("provider stream usage unavailable") from None

        if self._breaker is not None:
            self._breaker.record_success()


class MetaRuntime:
    provider_name = "meta-model-api"

    def __init__(
        self,
        *,
        origin: str,
        api_key: str,
        model_id: str,
        model_revision: str,
        model_digest: str,
        input_bound: int,
        timeout_seconds: float,
        proxy_token: str | None = None,
    ) -> None:
        base = cloud.validate_meta_origin(origin)
        if (
            not api_key
            or any(ch.isspace() or ord(ch) < 33 or ord(ch) > 126 for ch in api_key)
            or not model_id
            or not model_revision
            or not model_digest
            or type(input_bound) is not int
            or input_bound < 1
            or not 0 < timeout_seconds <= 300
        ):
            raise ValueError("invalid Meta runtime configuration")
        self._url = base.rstrip("/")
        if not self._url.endswith("/chat/completions"):
            self._url += "/chat/completions"
        self._key = api_key
        self._input_bound = input_bound
        self._timeout = timeout_seconds
        if proxy_token is not None and not re.fullmatch(r"[A-Za-z0-9_-]{32,128}", proxy_token):
            raise ValueError("invalid Meta egress credential")
        self._proxy_token = proxy_token
        self.model_id = model_id
        self.model_revision = model_revision
        self.model_digest = model_digest
        self._breaker = CircuitBreaker()

    def ready(self) -> bool:
        return cloud.meta_model_visible(
            origin=self._url,
            api_key=self._key,
            model_id=self.model_id,
            timeout_s=self._timeout,
            proxy_token=self._proxy_token,
        )

    def close(self) -> None:
        self._key = ""
        self._proxy_token = None

    def prepare(self, payload: _Payload, *, allow_stream: bool = False) -> MetaPrepared:
        if payload.modelId != self.model_id or (payload.input.stream and not allow_stream):
            raise ValueError("unsupported Meta request")
        # The provider currently accepts only auto when a tool choice is supplied.
        # Do not weaken a required or named choice by silently converting it to auto.
        if payload.input.tool_choice is not None and payload.input.tool_choice != "auto":
            raise ValueError("unsupported Meta tool choice")
        return MetaPrepared(
            payload,
            self._url,
            self._key,
            self._timeout,
            self._input_bound,
            self._proxy_token,
            breaker=self._breaker,
        )

    def provider_stats(self) -> dict[str, object]:
        snap = self._breaker.snapshot()
        snap["name"] = self.provider_name
        return {
            "primaryProvider": self.provider_name,
            "fallbackEnabled": False,
            "fallbackProviders": [],
            "fallbackActivations": 0,
            "fallbackSuccesses": 0,
            "fallbackFailures": 0,
            "terminalDenials": 0,
            "providers": {self.provider_name: snap},
        }
