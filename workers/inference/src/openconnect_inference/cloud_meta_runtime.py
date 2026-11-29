"""Meta chat adapter for the claimed inference execution boundary.

The beta composition remains gated until provider identity and recovery are
integrated and verified end to end.
"""
from __future__ import annotations

import threading
import time
import re

from openconnect_inference import cloud
from openconnect_inference.cloud_execution import ProviderInferenceResult, ProviderNotDispatched, ProviderUsageUnknown, _Payload


class MetaPrepared:
    input_is_provider_bound = True

    def __init__(self, payload: _Payload, url: str, key: str, timeout: float, input_bound: int, proxy_token: str | None):
        self.input_tokens = input_bound
        self._payload = payload
        self._url = url
        self._key = key
        self._timeout = timeout
        self._proxy_token = proxy_token

    def generate(self, max_output_tokens: int, *, cancel_event: threading.Event | None = None,
                 deadline_monotonic: float | None = None) -> ProviderInferenceResult:
        if (cancel_event is not None and cancel_event.is_set()) or (
                deadline_monotonic is not None and time.monotonic() >= deadline_monotonic):
            raise ProviderNotDispatched("generation cancelled before provider dispatch")
        timeout = self._timeout
        if deadline_monotonic is not None:
            timeout = min(timeout, max(0.001, deadline_monotonic - time.monotonic()))
        body = {"model": self._payload.modelId,
                "messages": [{"role": message.role, "content": message.content}
                             for message in self._payload.input.messages],
                "max_completion_tokens": max_output_tokens,
                "store": False}
        try:
            result = cloud.post_json(url=self._url, payload=body, api_key=self._key,
                                     timeout_s=timeout, max_attempts=1, proxy_token=self._proxy_token,
                                     expected_status=200)
            if result.get("model") != self._payload.modelId:
                raise ValueError("provider returned a different model")
            output, input_tokens, output_tokens = cloud.parse_meta_chat_response(result, max_output_tokens)
        except Exception:
            # A timeout or invalid response can follow a billable provider execution.
            raise ProviderUsageUnknown("provider usage unavailable") from None
        return ProviderInferenceResult(output, input_tokens, output_tokens, result["choices"][0]["finish_reason"])


class MetaRuntime:
    def __init__(self, *, origin: str, api_key: str, model_id: str, model_revision: str,
                 model_digest: str, input_bound: int, timeout_seconds: float, proxy_token: str | None = None):
        base = cloud.validate_meta_origin(origin)
        if (not api_key or
                any(ch.isspace() or ord(ch) < 33 or ord(ch) > 126 for ch in api_key) or
                not model_id or not model_revision or not model_digest or
                type(input_bound) is not int or input_bound < 1 or
                not 0 < timeout_seconds <= 300):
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

    def ready(self) -> bool:
        return cloud.meta_model_visible(origin=self._url, api_key=self._key,
                                        model_id=self.model_id, timeout_s=self._timeout, proxy_token=self._proxy_token)

    def close(self) -> None:
        self._key = ""
        self._proxy_token = None

    def prepare(self, payload: _Payload) -> MetaPrepared:
        if (payload.modelId != self.model_id or payload.input.stream or
                any(message.role == "tool" for message in payload.input.messages)):
            raise ValueError("unsupported Meta request")
        return MetaPrepared(payload, self._url, self._key, self._timeout, self._input_bound, self._proxy_token)
