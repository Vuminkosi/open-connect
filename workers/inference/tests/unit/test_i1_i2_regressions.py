"""Regression tests for I1/I2: cancellation/deadlines (VI-09), capability honesty (VI-08), claims (VI-12), compose (VI-11)."""

from __future__ import annotations

import base64
import dataclasses
import json
from pathlib import Path
import threading
import time
import uuid

from fastapi.testclient import TestClient

import openconnect_inference.app as app_module
from openconnect_inference import cloud_api
from openconnect_inference.cloud_execution import active_executions, execute_claimed
from openconnect_inference.cloud_llama_runtime import CloudLlamaRuntime, GenerationCancelled

AUTH = {"Authorization": "Bearer test-inference-token"}
RES_ID = "11111111-2222-3333-4444-555555555555"
CLAIM_ID = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
REQ_ID = "99999999-8888-7777-6666-555555555555"
DIGEST = "sha256:" + ("a" * 64)


def _make_envelope_body() -> bytes:
    payload = json.dumps(
        {
            "schemaVersion": "openconnect.cloud.inference.worker/v1",
            "requestId": REQ_ID,
            "modelId": "local-gguf-1",
            "input": {
                "messages": [{"role": "user", "content": "hello"}],
                "maxTokens": 32,
                "stream": False,
            },
        }
    ).encode("utf-8")
    envelope = {
        "schemaVersion": "openconnect.cloud.worker.inference/v1",
        "reservationId": RES_ID,
        "claimId": CLAIM_ID,
        "payload": base64.b64encode(payload).decode("ascii"),
        "key": base64.b64encode(b"\x01" * 32).decode("ascii"),
    }
    return json.dumps(envelope).encode("utf-8")


class _FakeConsumptionClient:
    def __init__(self) -> None:
        self.consumes = 0
        self.settlements: list[tuple[str, str, int, int]] = []

    def ready_deployment(self) -> str:
        return "dep-1"

    def consume(self, reservation_id: str, claim_id: str, payload: bytes, key: bytes) -> dict[str, object]:
        self.consumes += 1
        return {
            "status": "consumed",
            "modelId": "local-gguf-1",
            "modelRevision": "rev-1",
            "modelDigest": DIGEST,
            "reservedTokens": 128,
        }

    def settle(self, reservation_id: str, claim_id: str, input_tokens: int, output_tokens: int) -> bool:
        self.settlements.append((reservation_id, claim_id, input_tokens, output_tokens))
        return True


def test_dedicated_inference_cancellation_withholds_output_settles_once_and_holds_slot() -> None:
    """VI-09: cancellation stops generation, settles once, withholds output, and keeps capacity held until compute exits."""
    started = threading.Event()
    release = threading.Event()
    observed_active_during_run = 0
    observed_concurrent_rejected = False

    class _SlowModel:
        def tokenize(self, text: bytes, add_bos: bool = True, special: bool = False) -> list[int]:
            return [1, 2, 3, 4]

        def create_completion(self, *, prompt, max_tokens, temperature, stream, stop, stopping_criteria=None):
            nonlocal observed_active_during_run
            observed_active_during_run = active_executions()
            started.set()
            release.wait(timeout=3.0)
            assert stopping_criteria is not None and stopping_criteria[0]() is True
            return {
                "choices": [{"text": "revoked secret output"}],
                "usage": {"prompt_tokens": len(prompt), "completion_tokens": 5},
            }

    runtime = CloudLlamaRuntime(_SlowModel(), "local-gguf-1", "rev-1", DIGEST, context_tokens=512)
    client = _FakeConsumptionClient()
    body = _make_envelope_body()
    cancel_event = threading.Event()
    result_box: list[object] = []

    worker = threading.Thread(
        target=lambda: result_box.append(execute_claimed(body, runtime, client, cancel_event=cancel_event))
    )
    worker.start()
    assert started.wait(timeout=2.0)

    # While compute is still running, capacity slot MUST NOT be free for a second call.
    assert active_executions() == 1
    second = execute_claimed(body, runtime, client)
    observed_concurrent_rejected = second is None

    # Cancel and allow native compute to finish stopping.
    cancel_event.set()
    release.set()
    worker.join(timeout=3.0)

    assert observed_active_during_run == 1
    assert observed_concurrent_rejected is True
    assert active_executions() == 0
    # Output MUST be withheld after cancellation, and usage settled exactly once.
    assert result_box == [None]
    assert len(client.settlements) == 1
    assert client.settlements[0] == (RES_ID, CLAIM_ID, 4, 5)


def test_dedicated_inference_deadline_cancels_generation_and_settles_once() -> None:
    """VI-09: worker-owned deadline cancels generation and settles once."""

    class _TimeoutModel:
        def tokenize(self, text: bytes, add_bos: bool = True, special: bool = False) -> list[int]:
            return [1, 2, 3]

        def create_completion(self, *, prompt, max_tokens, temperature, stream, stop, stopping_criteria=None):
            time.sleep(0.08)
            if stopping_criteria and stopping_criteria[0]():
                raise GenerationCancelled("deadline exceeded", output_tokens=2)
            return {"choices": [{"text": "late"}], "usage": {"prompt_tokens": 3, "completion_tokens": 2}}

    runtime = CloudLlamaRuntime(_TimeoutModel(), "local-gguf-1", "rev-1", DIGEST, context_tokens=512)
    client = _FakeConsumptionClient()
    result = execute_claimed(_make_envelope_body(), runtime, client, deadline_seconds=0.05)

    assert result is None
    assert active_executions() == 0
    assert len(client.settlements) == 1
    assert client.settlements[0] == (RES_ID, CLAIM_ID, 3, 2)


def test_cloud_ready_reports_loaded_model_and_operations(monkeypatch) -> None:
    class _DummyModel:
        def tokenize(self, text: bytes, add_bos: bool = True, special: bool = False) -> list[int]:
            return [1]

        def create_completion(self, **kwargs):
            return {"choices": [{"text": "ok"}], "usage": {"prompt_tokens": 1, "completion_tokens": 1}}

    runtime = CloudLlamaRuntime(_DummyModel(), "local-gguf-1", "rev-1", DIGEST, context_tokens=512)
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "test-inference-token")
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN_FILE", raising=False)
    monkeypatch.setattr(cloud_api, "configured_client", lambda: _FakeConsumptionClient())
    monkeypatch.setattr(app_module, "settings", dataclasses.replace(
        app_module.settings, backend="python-transformers", fake_engine=False,
        model_device="cpu", cloud_url=None, cloud_api_key=None,
    ))
    app_module.app.state.cloud_inference_runtime = runtime
    try:
        tc = TestClient(app_module.app)
        # The legacy provider has no configured backend; this does not describe the dedicated Cloud runtime.
        assert tc.get("/health/ready").status_code == 503
        resp = tc.get("/internal/cloud/v1/inference/ready", headers=AUTH)
        assert resp.status_code == 200
        body = resp.json()
        assert body["status"] == "ready"
        assert body["modelId"] == "local-gguf-1"
        assert body["modelRevision"] == "rev-1"
        assert body["modelDigest"] == DIGEST
        assert body["operations"] == ["chat"]
        assert body["maxConcurrency"] == 1
    finally:
        app_module.app.state.cloud_inference_runtime = None


def test_generic_worker_reaps_expired_claims_and_honestly_advertises_real_capabilities(monkeypatch) -> None:
    """VI-08 & VI-12: expired claim frees 1-slot capacity; real mode does not advertise unimplemented stream."""
    app_module._tasks.clear()
    monkeypatch.setattr(
        app_module,
        "settings",
        dataclasses.replace(
            app_module.settings,
            worker_token="test-inference-token",
            fake_engine=False,
            cloud_url="https://api.example.test/v1",
            cloud_api_key="cloud-key",
            max_tasks=1,
        ),
    )
    monkeypatch.setattr(app_module.cloud_module, "privacy_zone_strict", lambda: False)

    tc = TestClient(app_module.app)
    caps = tc.get("/internal/v1/capabilities", headers=AUTH).json()
    assert caps["capabilities"] == ["chat"]
    assert "stream" not in caps["capabilities"]

    now = 1_000_000
    monkeypatch.setattr(app_module, "_now_ms", lambda: now)

    first = tc.post("/internal/v1/tasks/claim", headers=AUTH, json={"taskId": str(uuid.uuid4()), "leaseMs": 1000})
    assert first.status_code == 200

    # Still live -> 429.
    blocked = tc.post("/internal/v1/tasks/claim", headers=AUTH, json={"taskId": str(uuid.uuid4()), "leaseMs": 1000})
    assert blocked.status_code == 429

    # Advance past lease expiry -> expired claim is reaped and slot is reclaimed (200, not 429!).
    now = 1_002_000
    reclaimed = tc.post("/internal/v1/tasks/claim", headers=AUTH, json={"taskId": str(uuid.uuid4()), "leaseMs": 1000})
    assert reclaimed.status_code == 200


def test_inference_compose_does_not_overwrite_manifest_and_honors_empty_url_opt_out() -> None:
    """VI-11: standalone compose must not write fake modelId:none manifest or clobber empty URL."""
    compose_path = Path(__file__).resolve().parents[2] / "compose.yaml"
    content = compose_path.read_text(encoding="utf-8")
    assert '"modelId":"none"' not in content
    assert "${OC_INFERENCE_API_BASE_URL-https://api.meta.ai/v1}" in content
    assert "${OC_INFERENCE_API_BASE_URL:-" not in content
