import base64
import json
import shutil
import socket
import ssl
import subprocess
from pathlib import Path
from uuid import uuid4
import threading
import urllib.error
from http.server import BaseHTTPRequestHandler, HTTPServer

import pytest

from openconnect_inference.cloud import meta_model_visible, post_json, validate_cloud_url
from openconnect_inference.cloud_execution import (
    ProviderInferenceResult,
    ProviderUsageUnknown,
    _Payload,
    execute_claimed,
)
from openconnect_inference.cloud_meta_runtime import MetaRuntime


def payload(**overrides):
    value = {"schemaVersion": "openconnect.cloud.inference.worker/v1", "requestId": str(uuid4()),
             "modelId": "registry/model-a", "input": {"messages": [{"role": "user", "content": "fixture"}],
             "maxTokens": 4, "stream": False}}
    value.update(overrides)
    return value


def envelope(value):
    raw = json.dumps(value, separators=(",", ":")).encode()
    return json.dumps({"schemaVersion": "openconnect.cloud.worker.inference/v1", "reservationId": str(uuid4()),
                       "claimId": str(uuid4()), "payload": base64.b64encode(raw).decode(),
                       "key": base64.b64encode(bytes(32)).decode()}).encode()


def meta_stream(monkeypatch, chunks):
    monkeypatch.setattr("openconnect_inference.cloud.post_sse", lambda **_kwargs: iter(chunks))
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    value = payload()
    value["input"]["stream"] = True
    return runtime.prepare(_Payload.model_validate(value), allow_stream=True).generate_stream(4)


def test_meta_stream_requires_finish_and_provider_usage(monkeypatch):
    chunks = [
        {"model": "registry/model-a", "choices": [{"delta": {"content": "safe"}, "finish_reason": None}]},
        {"model": "registry/model-a", "choices": [{"delta": {}, "finish_reason": "stop"}],
         "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}},
    ]
    result = list(meta_stream(monkeypatch, chunks))
    assert result[0].content == "safe"
    assert result[-1].finish_reason == "stop"
    assert (result[-1].input_tokens, result[-1].output_tokens) == (2, 1)


@pytest.mark.parametrize("chunks", [
    [],
    [{"error": {"code": "model_not_found"}}],
    [{"choices": [{"delta": {"content": "partial"}, "finish_reason": None}]}],
    [{"choices": [{"delta": {}, "finish_reason": "stop"}]}],
    [{"choices": [{"delta": {}, "finish_reason": "stop"}],
      "usage": {"prompt_tokens": 2, "completion_tokens": 1}}],
    [{"choices": [{"delta": {}, "finish_reason": "stop"}],
      "usage": {"prompt_tokens": 2, "completion_tokens": 5, "total_tokens": 7}}],
])
def test_meta_stream_rejects_incomplete_or_invalid_provider_result(monkeypatch, chunks):
    with pytest.raises(ProviderUsageUnknown):
        list(meta_stream(monkeypatch, chunks))


class Prepared:
    input_tokens = 3

    def __init__(self, calls):
        self.calls = calls

    def generate(self, maximum):
        self.calls.append(("generate", maximum))
        return "output", 2


class Runtime:
    model_id = "registry/model-a"
    model_revision = "revision-1"
    model_digest = "sha256:" + "a" * 64

    def __init__(self, calls):
        self.calls = calls

    def prepare(self, value):
        self.calls.append(("prepare", value.modelId))
        return Prepared(self.calls)


class Client:
    def __init__(self, calls, reserved=7, model="registry/model-a", settle=True):
        self.calls = calls
        self.reserved = reserved
        self.model = model
        self.settled = settle

    def consume(self, reservation, claim, raw, key):
        self.calls.append(("consume", json.loads(raw)["modelId"], len(key)))
        return {"status": "consumed", "reservedTokens": self.reserved, "modelId": self.model, "modelRevision": "revision-1", "modelDigest": "sha256:" + "a" * 64}

    def settle(self, reservation, claim, input_tokens, output_tokens):
        self.calls.append(("settle", input_tokens, output_tokens))
        return self.settled

    def observe(self, reservation, claim, input_tokens, output_tokens):
        self.calls.append(("observe", input_tokens, output_tokens))
        return True


def test_only_settled_bounded_execution_returns_output():
    calls = []
    result = execute_claimed(envelope(payload()), Runtime(calls), Client(calls))
    assert result is not None
    assert result["output"] == "output"
    assert result["usage"] == {"inputTokens": 3, "outputTokens": 2}
    assert calls == [("prepare", "registry/model-a"), ("consume", "registry/model-a", 32),
                     ("generate", 4), ("settle", 3, 2)]


def test_unavailable_budget_model_or_settlement_never_returns_output():
    for reserved, model, settled, expected in [(6, "registry/model-a", True, False),
                                                (7, "other", True, False),
                                                (7, "registry/model-a", False, True)]:
        calls = []
        assert execute_claimed(envelope(payload()), Runtime(calls), Client(calls, reserved, model, settled)) is None
        assert any(item[0] == "generate" for item in calls) is expected


def test_untrusted_or_streaming_payload_never_consumes():
    for value in [payload(modelId="other"), payload(input={"messages": [{"role": "user", "content": "x"}],
                 "maxTokens": 4, "stream": True}), payload(extra="unexpected")]:
        calls = []
        assert execute_claimed(envelope(value), Runtime(calls), Client(calls)) is None
        assert not any(item[0] == "consume" for item in calls)
    assert execute_claimed(b"{}", None, None) is None


def test_overreported_or_malformed_usage_is_not_settled():
    calls = []
    class BadPrepared(Prepared):
        def generate(self, maximum):
            self.calls.append(("generate", maximum))
            return "output", maximum + 1
    class BadRuntime(Runtime):
        def prepare(self, value):
            self.calls.append(("prepare", value.modelId))
            return BadPrepared(self.calls)
    assert execute_claimed(envelope(payload()), BadRuntime(calls), Client(calls)) is None
    assert not any(item[0] == "settle" for item in calls)


def test_worker_refuses_changed_model_revision_or_digest():
    for field, value in [("modelRevision", "other"), ("modelDigest", "sha256:" + "b" * 64)]:
        calls = []
        class MismatchedClient(Client):
            def consume(self, reservation, claim, raw, key):
                result = super().consume(reservation, claim, raw, key)
                result[field] = value
                return result
        assert execute_claimed(envelope(payload()), Runtime(calls), MismatchedClient(calls)) is None
        assert not any(item[0] == "generate" for item in calls)


def test_provider_usage_settles_actual_input_within_reserved_bound():
    calls = []

    class ProviderPrepared(Prepared):
        def generate(self, maximum):
            self.calls.append(("generate", maximum))
            return ProviderInferenceResult("output", 2, 2)

    class ProviderRuntime(Runtime):
        def prepare(self, value):
            self.calls.append(("prepare", value.modelId))
            return ProviderPrepared(self.calls)

    result = execute_claimed(envelope(payload()), ProviderRuntime(calls), Client(calls))
    assert result is not None
    assert result["usage"] == {"inputTokens": 2, "outputTokens": 2}
    assert calls[-1] == ("settle", 2, 2)


def test_provider_usage_above_input_bound_never_releases_or_settles():
    calls = []

    class ProviderPrepared(Prepared):
        def generate(self, maximum):
            self.calls.append(("generate", maximum))
            return ProviderInferenceResult("output", 4, 1)

    class ProviderRuntime(Runtime):
        def prepare(self, value):
            return ProviderPrepared(self.calls)

    assert execute_claimed(envelope(payload()), ProviderRuntime(calls), Client(calls)) is None
    assert not any(item[0] == "settle" for item in calls)


def test_meta_provider_dispatch_occurs_after_claim_consumption(monkeypatch):
    calls = []

    def post(**kwargs):
        calls.append(("provider", kwargs["max_attempts"]))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "stop", "message": {"content": "answer"}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    result = execute_claimed(envelope(payload()), runtime, Client(calls))
    assert result is not None and result["usage"] == {"inputTokens": 2, "outputTokens": 1}
    assert result["finishReason"] == "stop"
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 1), ("settle", 2, 1)]


def test_meta_token_limited_text_reports_length_and_settles_usage(monkeypatch):
    calls = []
    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "length", "message": {"content": "partial"}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}
    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    result = execute_claimed(envelope(payload()), runtime, Client(calls))
    assert result is not None and result["output"] == "partial" and result["finishReason"] == "length"
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 4), ("settle", 2, 4)]


@pytest.mark.parametrize("content", [None, ""])
def test_meta_token_limited_empty_completion_records_usage_without_returning_an_answer(monkeypatch, content):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "length", "message": {"content": content}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 4), ("settle", 2, 4)]


def test_meta_empty_completion_preserves_observation_if_settlement_fails(monkeypatch):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "length", "message": {"content": ""}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}

    class FailedSettlement(Client):
        def settle(self, reservation, claim, input_tokens, output_tokens):
            self.calls.append(("settle", input_tokens, output_tokens))
            raise OSError("fixture: settlement service unavailable")

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, FailedSettlement(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 4), ("settle", 2, 4)]


@pytest.mark.parametrize("usage", [None, {"prompt_tokens": 2, "completion_tokens": 5, "total_tokens": 7},
                                   {"prompt_tokens": 4, "completion_tokens": 4, "total_tokens": 8}])
def test_meta_empty_completion_with_unverifiable_usage_remains_held(monkeypatch, usage):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "length", "message": {"content": ""}}],
                "usage": usage}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


@pytest.mark.parametrize("reason", ["stop", "content_filter", "tool_calls", "function_call"])
def test_meta_empty_completion_with_valid_usage_settles_without_answer(monkeypatch, reason):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": reason, "message": {"content": ""}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 4), ("settle", 2, 4)]


@pytest.mark.parametrize("reason", ["content_filter", "tool_calls", "function_call"])
def test_meta_filtered_or_tool_dependent_text_settles_without_answer(monkeypatch, reason):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": reason, "message": {"content": "partial"}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 1), ("settle", 2, 1)]


@pytest.mark.parametrize(("tool_field", "tool_value"), [
    ("tool_calls", [{"id": "call-1", "type": "function", "function": {"name": "unexecuted"}}]),
    ("function_call", {"name": "unexecuted"}),
])
def test_meta_tool_payload_with_stop_reason_settles_without_publishing_text(monkeypatch, tool_field, tool_value):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "stop", "message": {
            "role": "assistant", "content": "partial", tool_field: tool_value}}],
            "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1), ("observe", 2, 1), ("settle", 2, 1)]


def test_meta_non_assistant_response_is_not_published_or_settled(monkeypatch):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": "stop", "message": {
            "role": "user", "content": "not an assistant response"}}],
            "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


@pytest.mark.parametrize("reason", [None, "unknown"])
@pytest.mark.parametrize("content", ["", "partial"])
def test_meta_completion_with_unknown_finish_reason_remains_held(monkeypatch, reason, content):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": "registry/model-a", "choices": [{"finish_reason": reason, "message": {"content": content}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


def test_meta_provider_never_receives_an_unconsumed_or_unbudgeted_claim(monkeypatch):
    calls = []

    def forbidden_post(**_kwargs):
        raise AssertionError("provider was called without a consumed, funded claim")

    monkeypatch.setattr("openconnect_inference.cloud.post_json", forbidden_post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls, reserved=6)) is None
    assert calls == [("consume", "registry/model-a", 32)]

    class DenyingClient(Client):
        def consume(self, *_args):
            self.calls.append(("consume-denied",))
            return {"status": "unavailable"}

    calls.clear()
    assert execute_claimed(envelope(payload()), runtime, DenyingClient(calls)) is None
    assert calls == [("consume-denied",)]


def test_meta_ambiguous_failure_does_not_settle_assumed_zero_usage(monkeypatch):
    calls = []
    cancelled = threading.Event()

    def post(**_kwargs):
        calls.append(("provider", 1))
        cancelled.set()
        raise TimeoutError()

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls), cancel_event=cancelled) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


def test_meta_gateway_timeout_is_not_retried_or_settled_without_usage(monkeypatch):
    calls = []

    def timed_out(request, **_kwargs):
        calls.append(("provider", 1))
        raise urllib.error.HTTPError(request.full_url, 504, "gateway timeout", {}, None)

    monkeypatch.setattr("openconnect_inference.cloud._open_no_redirect", timed_out)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)

    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


def test_meta_duplicate_usage_response_keeps_consumed_claim_unsettled(monkeypatch):
    calls = []

    class Response:
        status = 200
        def __enter__(self): return self
        def __exit__(self, *_args): pass
        def read(self, _size):
            calls.append(("provider", 1))
            return (b'{"model":"registry/model-a","choices":[{"finish_reason":"stop",'
                    b'"message":{"content":"answer"}}],"usage":{"prompt_tokens":1,'
                    b'"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}')

    monkeypatch.setattr("openconnect_inference.cloud._open_no_redirect", lambda *_args, **_kwargs: Response())
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


@pytest.mark.parametrize("status", [201, 202, 206])
def test_meta_unexpected_success_status_does_not_publish_or_settle(monkeypatch, status):
    calls = []

    class Response:
        def __init__(self):
            self.status = status
        def __enter__(self): return self
        def __exit__(self, *_args): pass
        def read(self, _size):
            raise AssertionError("unexpected-status body must not be consumed")

    def open_response(*_args, **_kwargs):
        calls.append(("provider", 1))
        return Response()

    monkeypatch.setattr("openconnect_inference.cloud._open_no_redirect", open_response)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


@pytest.mark.parametrize("returned_model", [None, "registry/other-model"])
def test_meta_unverified_response_model_never_settles_or_returns_output(monkeypatch, returned_model):
    calls = []

    def post(**_kwargs):
        calls.append(("provider", 1))
        return {"model": returned_model, "choices": [{"finish_reason": "stop", "message": {"content": "answer"}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)
    assert execute_claimed(envelope(payload()), runtime, Client(calls)) is None
    assert calls == [("consume", "registry/model-a", 32), ("provider", 1)]


@pytest.mark.parametrize("cancel_during", ["consume", "dispatch"])
def test_meta_cancellation_before_dispatch_settles_zero(monkeypatch, cancel_during):
    calls = []
    cancelled = threading.Event()

    def forbidden_post(**_kwargs):
        pytest.fail("cancelled request reached the provider")

    monkeypatch.setattr("openconnect_inference.cloud.post_json", forbidden_post)
    runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="test-key", model_id="registry/model-a",
                          model_revision="revision-1", model_digest="sha256:" + "a" * 64,
                          input_bound=3, timeout_seconds=5)

    class CancellingClient(Client):
        def consume(self, *args):
            result = super().consume(*args)
            if cancel_during == "consume":
                cancelled.set()
            return result

    if cancel_during == "dispatch":
        original = runtime.prepare

        def prepare(value):
            prepared = original(value)
            generate = prepared.generate

            def cancel_then_generate(max_output_tokens, *, cancel_event=None, deadline_monotonic=None):
                cancelled.set()
                return generate(max_output_tokens, cancel_event=cancel_event, deadline_monotonic=deadline_monotonic)

            prepared.generate = cancel_then_generate
            return prepared

        monkeypatch.setattr(runtime, "prepare", prepare)

    assert execute_claimed(envelope(payload()), runtime, CancellingClient(calls), cancel_event=cancelled) is None
    assert calls == [("consume", "registry/model-a", 32), ("observe", 0, 0), ("settle", 0, 0)]


def test_meta_claim_uses_real_tls_and_settles_reported_usage(tmp_path, monkeypatch):
    if shutil.which("openssl") is None:
        pytest.skip("openssl is required for the local TLS fixture")
    certificate, key = tmp_path / "server.crt", tmp_path / "server.key"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=meta.test", "-addext", "subjectAltName=DNS:meta.test",
                    "-keyout", str(key), "-out", str(certificate)], check=True, capture_output=True)
    observed = []

    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            observed.append((self.path, self.headers.get("Authorization"),
                             json.loads(self.rfile.read(int(self.headers["Content-Length"])))))
            body = json.dumps({"model": "registry/model-a", "choices": [{"finish_reason": "stop", "message": {"content": "answer"}}],
                               "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_args):
            pass

    server = HTTPServer(("127.0.0.1", 0), Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certificate, key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    original_lookup = socket.getaddrinfo

    def local_lookup(host, port, *args, **kwargs):
        return original_lookup("127.0.0.1" if host in ("meta.test", "wrong.test") else host, port, *args, **kwargs)

    monkeypatch.setattr(socket, "getaddrinfo", local_lookup)
    monkeypatch.setattr("openconnect_inference.cloud.validate_meta_origin", validate_cloud_url)
    monkeypatch.setenv("SSL_CERT_FILE", str(certificate))
    monkeypatch.setenv("HTTPS_PROXY", "http://127.0.0.1:1")
    monkeypatch.setenv("https_proxy", "http://127.0.0.1:1")
    monkeypatch.setenv("NO_PROXY", "")
    monkeypatch.setenv("no_proxy", "")
    calls = []
    runtime = MetaRuntime(origin=f"https://meta.test:{server.server_port}/v1", api_key="test-key",
                          model_id="registry/model-a", model_revision="revision-1",
                          model_digest="sha256:" + "a" * 64, input_bound=3, timeout_seconds=5)
    thread.start()
    try:
        result = execute_claimed(envelope(payload()), runtime, Client(calls))
        assert result is not None and result["usage"] == {"inputTokens": 2, "outputTokens": 1}
        assert calls == [("consume", "registry/model-a", 32), ("observe", 2, 1), ("settle", 2, 1)]
        assert observed == [("/v1/chat/completions", "Bearer test-key", {
            "model": "registry/model-a", "messages": [{"role": "user", "content": "fixture"}],
            "max_completion_tokens": 4, "store": False})]
        wrong_host = MetaRuntime(origin=f"https://wrong.test:{server.server_port}/v1", api_key="test-key",
                                 model_id="registry/model-a", model_revision="revision-1",
                                 model_digest="sha256:" + "a" * 64, input_bound=3, timeout_seconds=5)
        failed_calls = []
        assert execute_claimed(envelope(payload()), wrong_host, Client(failed_calls)) is None
        assert failed_calls == [("consume", "registry/model-a", 32)]
        assert len(observed) == 1
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)


def test_meta_readiness_uses_verified_tls_without_sending_prompt(tmp_path, monkeypatch):
    if shutil.which("openssl") is None:
        pytest.skip("openssl is required for the local TLS fixture")
    certificate, key = tmp_path / "server.crt", tmp_path / "server.key"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=meta.test", "-addext", "subjectAltName=DNS:meta.test",
                    "-keyout", str(key), "-out", str(certificate)], check=True, capture_output=True)
    observed = []

    class Handler(BaseHTTPRequestHandler):
        redirect = False

        def do_GET(self):
            observed.append((self.path, self.headers.get("Authorization"), self.headers.get("Content-Length")))
            if self.redirect:
                self.send_response(302)
                self.send_header("Location", "/redirected")
                self.end_headers()
                return
            body = b'{"object":"list","data":[{"id":"muse-spark-1.3"}]}'
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_args):
            pass

    server = HTTPServer(("127.0.0.1", 0), Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certificate, key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    original_lookup = socket.getaddrinfo

    def local_lookup(host, port, *args, **kwargs):
        return original_lookup("127.0.0.1" if host in ("meta.test", "wrong.test") else host, port, *args, **kwargs)

    monkeypatch.setattr(socket, "getaddrinfo", local_lookup)
    monkeypatch.setattr("openconnect_inference.cloud.validate_meta_origin", validate_cloud_url)
    monkeypatch.setenv("SSL_CERT_FILE", str(certificate))
    monkeypatch.setenv("HTTPS_PROXY", "http://127.0.0.1:1")
    monkeypatch.setenv("https_proxy", "http://127.0.0.1:1")
    monkeypatch.setenv("NO_PROXY", "")
    monkeypatch.setenv("no_proxy", "")
    thread.start()
    try:
        args = {"api_key": "fixture-key", "model_id": "muse-spark-1.3", "timeout_s": 5}
        assert meta_model_visible(origin=f"https://meta.test:{server.server_port}/v1", **args)
        assert observed == [("/v1/models", "Bearer fixture-key", None)]
        assert not meta_model_visible(origin=f"https://wrong.test:{server.server_port}/v1", **args)
        assert len(observed) == 1
        Handler.redirect = True
        assert not meta_model_visible(origin=f"https://meta.test:{server.server_port}/v1", **args)
        assert len(observed) == 2
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)


def test_meta_proxy_is_used_even_when_environment_requests_bypass(monkeypatch):
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen(1)
    listener.settimeout(5)
    address = f"meta-egress:{listener.getsockname()[1]}"
    monkeypatch.setattr("openconnect_inference.cloud._META_PROXY_ADDRESS", address)
    monkeypatch.setenv("NO_PROXY", "*")
    monkeypatch.setenv("no_proxy", "*")
    original_lookup = socket.getaddrinfo

    def lookup(host, port, *args, **kwargs):
        assert host == "meta-egress", "the request bypassed the approved egress relay"
        return original_lookup("127.0.0.1", port, *args, **kwargs)

    monkeypatch.setattr(socket, "getaddrinfo", lookup)
    observed = []

    def serve():
        connection, _ = listener.accept()
        with connection:
            data = b""
            while b"\r\n\r\n" not in data:
                data += connection.recv(4096)
            observed.append(data)
            connection.sendall(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")

    thread = threading.Thread(target=serve, daemon=True)
    thread.start()
    try:
        assert not meta_model_visible(origin="https://api.meta.ai/v1", api_key="provider-secret",
                                      model_id="muse-spark-1.3", timeout_s=5, proxy_token="a" * 40)
        thread.join(timeout=5)
        assert not thread.is_alive()
        assert len(observed) == 1
        assert observed[0].startswith(b"CONNECT api.meta.ai:443 HTTP/")
        assert b"Proxy-Authorization: Basic " in observed[0]
        assert b"provider-secret" not in observed[0]
    finally:
        listener.close()


def test_meta_worker_relay_and_provider_tls_fixture_end_to_end(tmp_path, monkeypatch):
    if shutil.which("openssl") is None or shutil.which("node") is None:
        pytest.skip("openssl and node are required for the local relay fixture")
    certificate, key = tmp_path / "server.crt", tmp_path / "server.key"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=api.meta.ai", "-addext", "subjectAltName=DNS:api.meta.ai",
                    "-keyout", str(key), "-out", str(certificate)], check=True, capture_output=True)
    observed = []

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            observed.append((self.path, self.headers.get("Authorization"), self.headers.get("Proxy-Authorization"), None))
            body = b'{"object":"list","data":[{"id":"muse-spark-1.3"}]}'
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_POST(self):
            payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            observed.append((self.path, self.headers.get("Authorization"), self.headers.get("Proxy-Authorization"), payload))
            body = b'{"model":"muse-spark-1.3","choices":[{"finish_reason":"stop","message":{"content":"answer"}}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}'
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_args):
            pass

    server = HTTPServer(("127.0.0.1", 0), Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certificate, key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    module = (Path(__file__).resolve().parents[4] / "infra" / "beta" / "meta-egress-proxy.mjs").as_uri()
    script = ("import net from 'node:net';const m=await import(process.argv[1]);"
              "const s=m.createMetaEgressProxy({token:'a'.repeat(40),dial:()=>net.connect(Number(process.argv[2]),'127.0.0.1')});"
              "s.listen(0,'127.0.0.1',()=>console.log(s.address().port));")
    process = subprocess.Popen(["node", "--input-type=module", "-e", script, module, str(server.server_port)],
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    thread.start()
    try:
        assert process.stdout is not None
        proxy_port = int(process.stdout.readline().strip())
        monkeypatch.setattr("openconnect_inference.cloud._META_PROXY_ADDRESS", f"127.0.0.1:{proxy_port}")
        monkeypatch.setenv("SSL_CERT_FILE", str(certificate))
        monkeypatch.setenv("NO_PROXY", "*")
        monkeypatch.setenv("no_proxy", "*")
        assert meta_model_visible(origin="https://api.meta.ai/v1", api_key="provider-fixture",
                                  model_id="muse-spark-1.3", timeout_s=5, proxy_token="a" * 40)
        assert observed == [("/v1/models", "Bearer provider-fixture", None, None)]
        result = post_json(url="https://api.meta.ai/v1/chat/completions", api_key="provider-fixture", timeout_s=5,
                           payload={"model": "muse-spark-1.3", "messages": [{"role": "user", "content": "fixture"}]},
                           max_attempts=1, proxy_token="a" * 40)
        assert result["model"] == "muse-spark-1.3"
        assert observed[-1] == ("/v1/chat/completions", "Bearer provider-fixture", None,
                                {"model": "muse-spark-1.3", "messages": [{"role": "user", "content": "fixture"}]})
        assert not meta_model_visible(origin="https://api.meta.ai/v1", api_key="provider-fixture",
                                      model_id="muse-spark-1.3", timeout_s=5, proxy_token="b" * 40)
        assert len(observed) == 2
    finally:
        process.terminate()
        process.wait(timeout=5)
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)
        if process.stdout is not None:
            process.stdout.close()
        if process.stderr is not None:
            process.stderr.close()
