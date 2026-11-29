"""Unit and contract tests for Meta streaming, tools, structured output, and provider failover."""
from __future__ import annotations

import base64
import io
import json
import threading
import time
from uuid import uuid4

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from openconnect_inference import cloud, cloud_api
from openconnect_inference.cloud import CloudLegFailed, CloudPolicyDenied
from openconnect_inference.cloud_execution import (
    ProviderInferenceResult,
    ProviderNotDispatched,
    ProviderUsageUnknown,
    _Payload,
    execute_claimed,
)
from openconnect_inference.cloud_meta_runtime import MetaRuntime
from openconnect_inference.provider_failover import (
    CircuitBreaker,
    CircuitBreakerConfig,
    FailoverRuntime,
    ProviderAuthError,
    ProviderTransientError,
    is_retryable_failure,
    is_terminal_denial,
)


def _payload(**input_overrides) -> dict[str, object]:
    inp: dict[str, object] = {
        "messages": [{"role": "user", "content": "hello"}],
        "maxTokens": 32,
        "stream": False,
    }
    inp.update(input_overrides)
    return {
        "schemaVersion": "openconnect.cloud.inference.worker/v1",
        "requestId": str(uuid4()),
        "modelId": "muse-spark-1.3-contributor",
        "input": inp,
    }


def _envelope(payload_dict: dict[str, object], *, reservation_id: str | None = None, claim_id: str | None = None) -> bytes:
    raw = json.dumps(payload_dict, separators=(",", ":")).encode()
    return json.dumps({
        "schemaVersion": "openconnect.cloud.worker.inference/v1",
        "reservationId": reservation_id or str(uuid4()),
        "claimId": claim_id or str(uuid4()),
        "payload": base64.b64encode(raw).decode(),
        "key": base64.b64encode(bytes(32)).decode(),
    }).encode()


class _StubClient:
    def __init__(self, reserved: int = 1048608):
        self.reserved = reserved
        self.calls: list[tuple[object, ...]] = []

    def ready_deployment(self) -> str:
        return "11111111-1111-1111-1111-111111111111"

    def consume(self, reservation, claim, raw, key):
        self.calls.append(("consume", claim))
        return {
            "status": "consumed",
            "reservedTokens": self.reserved,
            "modelId": "muse-spark-1.3-contributor",
            "modelRevision": "rev-1",
            "modelDigest": "sha256:" + "a" * 64,
        }

    def observe(self, reservation, claim, input_tokens, output_tokens):
        self.calls.append(("observe", input_tokens, output_tokens))
        return True

    def settle(self, reservation, claim, input_tokens, output_tokens):
        self.calls.append(("settle", input_tokens, output_tokens))
        return True


def _meta_runtime() -> MetaRuntime:
    return MetaRuntime(
        origin="https://api.meta.ai/v1",
        api_key="server-secret-key",
        model_id="muse-spark-1.3-contributor",
        model_revision="rev-1",
        model_digest="sha256:" + "a" * 64,
        input_bound=1048576,
        timeout_seconds=10,
    )


# --- Meta streaming, structured output, and tool calling ----------------------


@pytest.mark.parametrize("status", [None, 500, 503])
def test_meta_ambiguous_failure_does_not_retry_or_switch_provider(monkeypatch, status):
    calls = []

    def failed_post(**_kwargs):
        calls.append("meta")
        raise CloudLegFailed("unavailable", status_code=status, retryable=True)

    monkeypatch.setattr(cloud, "post_json", failed_post)
    fallback = _MockRuntime("local-gguf", lambda _m, _c: calls.append("fallback"), ready=True)
    runtime = FailoverRuntime(primary_name="meta-model-api", primary_runtime=_meta_runtime(),
                              fallbacks=[("local-gguf", fallback)], fallback_enabled=True)
    with pytest.raises(ProviderUsageUnknown):
        runtime.prepare(_Payload.model_validate(_payload()), claim_id=str(uuid4())).generate(32)
    assert calls == ["meta"]


@pytest.mark.parametrize("choice", ["required", "none", {"type": "function", "function": {"name": "add"}}])
def test_meta_rejects_unsupported_tool_choice_before_claim_consumption(choice):
    payload = _payload(tool_choice=choice, tools=[{"type": "function", "function": {"name": "add"}}])
    client = _StubClient()
    result = execute_claimed(_envelope(payload), runtime=_meta_runtime(), client=client)
    assert result is None
    assert client.calls == []


def test_meta_streaming_sse_deltas_with_cancellation_and_deadline(monkeypatch):
    sse_lines = [
        b'data: {"model":"muse-spark-1.3-contributor","choices":[{"delta":{"content":"Hello "},"finish_reason":null}]}\n',
        b'\n',
        b'data: {"model":"muse-spark-1.3-contributor","choices":[{"delta":{"content":"world"},"finish_reason":"stop"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}\n',
        b'data: [DONE]\n',
    ]

    class FakeSSEResponse:
        status = 200

        def __init__(self, lines):
            self._buf = io.BytesIO(b"".join(lines))

        def __enter__(self):
            return self

        def __exit__(self, *_args):
            return False

        def readline(self, limit=-1):
            return self._buf.readline(limit)

    seen_bodies = []

    def fake_open(request, timeout):
        seen_bodies.append(json.loads(request.data.decode("utf-8")))
        assert request.headers["Authorization"] == "Bearer server-secret-key"
        return FakeSSEResponse(sse_lines)

    monkeypatch.setattr(cloud, "_open_no_redirect", fake_open)
    runtime = _meta_runtime()
    parsed = _Payload.model_validate(_payload(stream=True))
    prepared = runtime.prepare(parsed, allow_stream=True)
    deltas = list(prepared.generate_stream(32))
    assert [d.content for d in deltas] == ["Hello ", "world"]
    assert deltas[-1].finish_reason == "stop"
    assert deltas[-1].input_tokens == 4
    assert deltas[-1].output_tokens == 2
    assert seen_bodies[0]["stream"] is True
    assert seen_bodies[0]["stream_options"] == {"include_usage": True}

    # Cancellation stops SSE iteration cooperatively.
    cancel = threading.Event()
    received = []
    for delta in prepared.generate_stream(32, cancel_event=cancel):
        received.append(delta.content)
        cancel.set()
    assert received == ["Hello "]

    # Pre-cancelled raises ProviderNotDispatched without contacting provider.
    with pytest.raises(ProviderNotDispatched):
        list(prepared.generate_stream(32, cancel_event=cancel))

    # Expired deadline raises ProviderNotDispatched.
    with pytest.raises(ProviderNotDispatched):
        list(prepared.generate_stream(32, deadline_monotonic=time.monotonic() - 1.0))


def test_meta_structured_response_and_tool_calling(monkeypatch):
    seen_payloads = []

    def fake_post(**kwargs):
        seen_payloads.append(kwargs["payload"])
        return {
            "model": "muse-spark-1.3-contributor",
            "choices": [
                {
                    "finish_reason": "tool_calls",
                    "message": {
                        "role": "assistant",
                        "content": "",
                        "tool_calls": [
                            {
                                "id": "call_1",
                                "type": "function",
                                "function": {"name": "get_weather", "arguments": '{"city":"Nairobi"}'},
                            }
                        ],
                    },
                }
            ],
            "usage": {"prompt_tokens": 12, "completion_tokens": 8, "total_tokens": 20},
        }

    monkeypatch.setattr(cloud, "post_json", fake_post)
    runtime = _meta_runtime()
    client = _StubClient()
    req_payload = _payload(
        messages=[
            {"role": "user", "content": "Weather in Nairobi?"},
            {"role": "tool", "content": '{"temp_c":22}', "tool_call_id": "call_0", "name": "get_weather"},
        ],
        tools=[{"type": "function", "function": {"name": "get_weather", "parameters": {"type": "object"}}}],
        tool_choice="auto",
        response_format={"type": "json_object"},
    )
    result = execute_claimed(_envelope(req_payload), runtime, client)
    assert result is not None
    assert result["finishReason"] == "tool_calls"
    assert result["executedProvider"] == "meta-model-api"
    assert result["fallbackUsed"] is False
    assert result["toolCalls"] == [
        {
            "id": "call_1",
            "type": "function",
            "function": {"name": "get_weather", "arguments": '{"city":"Nairobi"}'},
        }
    ]
    assert result["usage"] == {"inputTokens": 12, "outputTokens": 8}
    assert seen_payloads[0]["tools"] == req_payload["input"]["tools"]
    assert seen_payloads[0]["tool_choice"] == "auto"
    assert seen_payloads[0]["response_format"] == {"type": "json_object"}
    assert seen_payloads[0]["messages"][1]["tool_call_id"] == "call_0"
    assert ("settle", 12, 8) in client.calls


# --- Circuit breaker transitions ----------------------------------------------


def test_circuit_breaker_open_half_open_close_and_reopen():
    now = [100.0]
    breaker = CircuitBreaker(
        CircuitBreakerConfig(failure_threshold=2, recovery_timeout_s=10.0, half_open_max_calls=1),
        clock=lambda: now[0],
    )
    assert breaker.state == "closed"
    assert breaker.allow_request() is True

    breaker.record_failure("http-503")
    assert breaker.state == "closed"
    breaker.record_failure("http-503")
    assert breaker.state == "open"
    assert breaker.allow_request() is False
    assert breaker.failure_rate() == 1.0

    # Advance past recovery timeout -> half_open
    now[0] += 10.5
    assert breaker.state == "half_open"
    assert breaker.allow_request() is True
    # Only half_open_max_calls=1 allowed concurrently in half_open
    assert breaker.allow_request() is False

    # Probe failure re-opens immediately
    breaker.record_failure("http-429")
    assert breaker.state == "open"

    # Advance again -> half_open -> probe success closes circuit
    now[0] += 10.5
    assert breaker.allow_request() is True
    breaker.record_success()
    assert breaker.state == "closed"
    snap = breaker.snapshot()
    assert snap["healthy"] is True
    assert snap["totalRequests"] == 4
    assert snap["totalSuccesses"] == 1
    assert snap["totalFailures"] == 3


# --- Failover on 429/5xx, terminal denials, epoch pinning ---------------------


class _MockPrepared:
    input_tokens = 5
    input_is_provider_bound = True

    def __init__(self, fn):
        self._fn = fn

    def generate(self, max_output_tokens, *, cancel_event=None, deadline_monotonic=None):
        return self._fn(max_output_tokens)


class _MockRuntime:
    model_id = "muse-spark-1.3-contributor"
    model_revision = "rev-1"
    model_digest = "sha256:" + "a" * 64

    def __init__(self, name: str, fn, *, ready: bool = True):
        self.name = name
        self._fn = fn
        self._ready = ready
        self.calls = 0

    def ready(self) -> bool:
        return self._ready

    def close(self) -> None:
        pass

    def prepare(self, payload):
        def _run(max_tokens):
            self.calls += 1
            return self._fn(max_tokens, self.calls)

        return _MockPrepared(_run)


@pytest.mark.parametrize(
    "error",
    [
        ProviderTransientError("rate limited", status_code=429),
        ProviderTransientError("upstream 503", status_code=503),
        CloudLegFailed("timeout", retryable=True),
        TimeoutError("socket timed out"),
        ConnectionError("connection reset"),
    ],
)
def test_retryable_transient_failures_trigger_fallback_when_enabled(error):
    primary = _MockRuntime("meta-model-api", lambda _m, _c: (_ for _ in ()).throw(error))
    fallback = _MockRuntime("local-gguf", lambda _m, _c: ProviderInferenceResult("local-ok", 5, 3, "stop"))
    failover = FailoverRuntime(
        primary_name="meta-model-api",
        primary_runtime=primary,
        fallbacks=[("local-gguf", fallback)],
        fallback_enabled=True,
        max_retries_per_provider=1,
    )
    client = _StubClient()
    result = execute_claimed(_envelope(_payload()), failover, client)
    assert result is not None
    assert result["output"] == "local-ok"
    assert result["executedProvider"] == "local-gguf"
    assert result["fallbackUsed"] is True
    assert primary.calls == 2  # initial + 1 bounded retry
    assert fallback.calls == 1
    stats = failover.provider_stats()
    assert stats["fallbackActivations"] == 1
    assert stats["fallbackSuccesses"] == 1
    assert stats["fallbackFailures"] == 0


def test_disabled_fallback_never_invokes_local_provider():
    primary = _MockRuntime(
        "meta-model-api",
        lambda _m, _c: (_ for _ in ()).throw(ProviderTransientError("rate limited", status_code=429)),
    )
    fallback = _MockRuntime("local-gguf", lambda _m, _c: ProviderInferenceResult("local-ok", 5, 3, "stop"))
    failover = FailoverRuntime(
        primary_name="meta-model-api",
        primary_runtime=primary,
        fallbacks=[("local-gguf", fallback)],
        fallback_enabled=False,
        max_retries_per_provider=1,
    )
    assert execute_claimed(_envelope(_payload()), failover, _StubClient()) is None
    assert fallback.calls == 0
    assert failover.provider_stats()["fallbackActivations"] == 0


@pytest.mark.parametrize(
    "terminal_error",
    [
        CloudPolicyDenied("privacy_blocked"),
        ProviderAuthError("unauthorized", status_code=401),
        ProviderAuthError("forbidden", status_code=403),
        CloudLegFailed("forbidden", status_code=403, retryable=False),
    ],
)
def test_privacy_and_auth_denials_are_terminal_zero_fallback(terminal_error):
    assert is_terminal_denial(terminal_error) is True
    assert is_retryable_failure(terminal_error) is False

    primary = _MockRuntime("meta-model-api", lambda _m, _c: (_ for _ in ()).throw(terminal_error))
    fallback = _MockRuntime("local-gguf", lambda _m, _c: ProviderInferenceResult("local-ok", 5, 3, "stop"))
    failover = FailoverRuntime(
        primary_name="meta-model-api",
        primary_runtime=primary,
        fallbacks=[("local-gguf", fallback)],
        fallback_enabled=True,
        max_retries_per_provider=2,
    )
    assert execute_claimed(_envelope(_payload()), failover, _StubClient()) is None
    assert primary.calls == 1  # zero retries
    assert fallback.calls == 0  # zero fallback
    stats = failover.provider_stats()
    assert stats["terminalDenials"] == 1
    assert stats["fallbackActivations"] == 0


def test_committed_tool_actions_never_fall_back_to_second_provider():
    primary = _MockRuntime(
        "meta-model-api",
        lambda _m, _c: (_ for _ in ()).throw(ProviderTransientError("503 after tool", status_code=503)),
    )
    fallback = _MockRuntime("local-gguf", lambda _m, _c: ProviderInferenceResult("should-not-run", 5, 3, "stop"))
    failover = FailoverRuntime(
        primary_name="meta-model-api",
        primary_runtime=primary,
        fallbacks=[("local-gguf", fallback)],
        fallback_enabled=True,
        max_retries_per_provider=0,
    )
    # Payload with tool role message represents an execution containing committed tool actions.
    tool_payload = _payload(
        messages=[
            {"role": "user", "content": "run tool"},
            {"role": "tool", "content": '{"ok":true}', "tool_call_id": "call_1"},
        ]
    )
    assert execute_claimed(_envelope(tool_payload), failover, _StubClient()) is None
    assert primary.calls == 1
    assert fallback.calls == 0


def test_epoch_pinned_provider_selection_prevents_split_execution():
    primary = _MockRuntime(
        "meta-model-api",
        lambda _m, _c: (_ for _ in ()).throw(ProviderTransientError("transient", status_code=503)),
    )
    fallback = _MockRuntime("local-gguf", lambda _m, _c: ProviderInferenceResult("fallback-ok", 5, 2, "stop"))
    failover = FailoverRuntime(
        primary_name="meta-model-api",
        primary_runtime=primary,
        fallbacks=[("local-gguf", fallback)],
        fallback_enabled=True,
        max_retries_per_provider=0,
    )
    res_id, claim_id = str(uuid4()), str(uuid4())
    # First execution for this epoch falls back to local-gguf and pins the epoch to local-gguf.
    first = execute_claimed(
        _envelope(_payload(), reservation_id=res_id, claim_id=claim_id),
        failover,
        _StubClient(),
    )
    assert first is not None and first["executedProvider"] == "local-gguf"
    assert primary.calls == 1 and fallback.calls == 1

    # Re-entering the same epoch stays pinned to local-gguf and never splits back to primary.
    second = execute_claimed(
        _envelope(_payload(), reservation_id=res_id, claim_id=claim_id),
        failover,
        _StubClient(),
    )
    assert second is not None and second["executedProvider"] == "local-gguf"
    assert primary.calls == 1
    assert fallback.calls == 2


# --- Ready & Provider Stats HTTP endpoints ------------------------------------


def test_ready_and_provider_stats_endpoints_report_health_and_fallback_metrics(monkeypatch):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "stats-test-token")
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN_FILE", raising=False)
    monkeypatch.setattr(cloud_api, "configured_client", lambda: _StubClient())

    primary = _MockRuntime(
        "meta-model-api",
        lambda _m, _c: (_ for _ in ()).throw(ProviderTransientError("503", status_code=503)),
        ready=True,
    )
    fallback = _MockRuntime("local-gguf", lambda _m, _c: ProviderInferenceResult("ok", 5, 2, "stop"), ready=True)
    failover = FailoverRuntime(
        primary_name="meta-model-api",
        primary_runtime=primary,
        fallbacks=[("local-gguf", fallback)],
        fallback_enabled=True,
        max_retries_per_provider=0,
    )
    app = FastAPI()
    app.state.cloud_inference_runtime = failover
    app.include_router(cloud_api.router)
    http = TestClient(app)
    headers = {"Authorization": "Bearer stats-test-token"}

    # Auth enforced on /providers/stats
    assert http.get("/internal/cloud/v1/inference/providers/stats").status_code == 401

    # Trigger one fallback execution
    resp = http.post(
        "/internal/cloud/v1/inference/execute",
        headers={**headers, "content-type": "application/json", "x-openconnect-inference-response": "provider-meta-v1"},
        content=_envelope(_payload()),
    )
    assert resp.status_code == 200
    body = resp.json()
    assert body["executedProvider"] == "local-gguf"
    assert body["fallbackUsed"] is True
    assert resp.headers["x-openconnect-executed-provider"] == "local-gguf"
    assert resp.headers["x-openconnect-fallback-used"] == "true"

    # /ready includes provider health & stats
    ready_resp = http.get("/internal/cloud/v1/inference/ready", headers=headers)
    assert ready_resp.status_code == 200
    ready_json = ready_resp.json()
    assert "providers" in ready_json
    assert ready_json["providers"]["primaryProvider"] == "meta-model-api"
    assert ready_json["providers"]["fallbackActivations"] == 1

    # /providers/stats returns full circuit & failure metrics
    stats_resp = http.get("/internal/cloud/v1/inference/providers/stats", headers=headers)
    assert stats_resp.status_code == 200
    assert stats_resp.headers["cache-control"] == "no-store"
    stats_json = stats_resp.json()
    assert stats_json["fallbackEnabled"] is True
    assert stats_json["fallbackActivations"] == 1
    assert stats_json["fallbackSuccesses"] == 1
    assert stats_json["providers"]["meta-model-api"]["totalFailures"] == 1
    assert stats_json["providers"]["meta-model-api"]["failureRate"] == 1.0
    assert stats_json["providers"]["local-gguf"]["totalSuccesses"] == 1
    assert stats_json["providers"]["local-gguf"]["circuitState"] == "closed"
