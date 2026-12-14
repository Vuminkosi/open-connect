"""API tests for the transcription worker (health, auth, execute, tasks)."""

import base64
import struct
import threading
import time
import uuid
from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace

import pytest
from fastapi.testclient import TestClient

from openconnect_transcription import app as app_module
from openconnect_transcription.app import app
from openconnect_transcription.config import Settings
from openconnect_transcription.engine import TranscriptResult

client = TestClient(app)


def test_pending_duplicate_returns_conflict_without_starting_execution(monkeypatch) -> None:
    def pending(*_args):
        raise app_module.IdempotencyPendingTimeout()

    monkeypatch.setattr(app_module._idempotency, "execute", pending)
    response = client.post(
        "/internal/v1/execute",
        json={**_execute(), "idempotencyKey": str(uuid.uuid4())},
        headers=_auth(),
    )
    assert response.status_code == 409
    assert response.json() == {"detail": "idempotency_in_progress"}

REQUEST_ID = "123e4567-e89b-42d3-a456-426614174000"


def make_wav(frames: int = 1600) -> str:
    frame_bytes = 2  # mono 16-bit
    pcm = (b"\x01\x02" * (frames * frame_bytes // 2 + 1))[: frames * frame_bytes]
    header = struct.pack(
        "<4sI4s4sIHHIIHH4sI",
        b"RIFF",
        36 + len(pcm),
        b"WAVE",
        b"fmt ",
        16,
        1,
        1,
        16_000,
        16_000 * frame_bytes,
        frame_bytes,
        16,
        b"data",
        len(pcm),
    )
    return base64.b64encode(header + pcm).decode("ascii")


def _settings(**overrides) -> Settings:
    params = {
        "worker_token": "local-test-token",
        "backend": "local-fake",
        "fake_engine": True,
        "is_production": False,
        "model_device": "auto",
        "cloud_url": None,
        "cloud_api_key": None,
        "route_order": "local-first",
        "cloud_timeout_ms": 5000,
        "privacy_zone": "",
        "privacy_mode": "strict-local",
        "model_id": None,
        "model_revision": None,
        "model_dir": "/models",
        "endpoint_url": None,
        "max_audio_bytes": 5_242_880,
        "max_duration_ms": 60_000,
        "max_tasks": 1_000,
        "default_lease_ms": 30_000,
        "default_locale": "en",
    }
    params.update(overrides)
    return Settings(**params)  # type: ignore[arg-type]


@pytest.fixture(autouse=True)
def _configured(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _settings())
    app_module._tasks.clear()
    app_module._idempotency.clear()


def _auth() -> dict[str, str]:
    return {"Authorization": "Bearer local-test-token"}


def _execute(**overrides) -> dict:
    body = {
        "schemaVersion": "openconnect.v1",
        "requestId": REQUEST_ID,
        "input": {
            "audioBase64": make_wav(),
            "mimeType": "audio/wav",
            "sampleRateHz": 16_000,
            "channels": 1,
            "bitsPerSample": 16,
            "durationMs": 100,
            "locale": "en",
        },
    }
    body["input"].update(overrides)
    return body


def test_live_and_ready_are_distinct() -> None:
    assert client.get("/health/live").json() == {"status": "live"}
    body = client.get("/health/ready").json()
    assert body["status"] == "ready"
    assert body["capabilities"] == ["transcribe-final", "transcribe-recorded"]


def test_protected_routes_require_auth() -> None:
    assert client.get("/internal/v1/capabilities").status_code == 401
    assert client.post("/internal/v1/execute", json=_execute()).status_code == 401
    assert client.post("/internal/v1/tasks/claim", json={}).status_code == 401


def test_missing_token_fails_closed() -> None:
    app_module.settings = _settings(worker_token=None)
    response = client.get("/internal/v1/capabilities", headers=_auth())
    assert response.status_code == 503
    assert response.json()["detail"] == "worker unavailable"


def test_capabilities_report_engine_and_privacy() -> None:
    body = client.get("/internal/v1/capabilities", headers=_auth()).json()
    assert body["worker"] == "transcription"
    assert body["engine"] == "fake-bounded"
    assert body["privacyMode"] == "strict-local"
    assert body["remoteBlocked"] is False
    assert body["supportsPartials"] is False
    assert 16_000 in body["sampleRatesHz"]


def test_execute_final_transcript_with_revision() -> None:
    response = client.post("/internal/v1/execute", json=_execute(), headers=_auth())
    assert response.status_code == 200
    body = response.json()
    assert body["isFinal"] is True
    assert body["revision"] == 1
    assert body["durationMs"] == 100
    assert body["locale"] == "en"
    assert len(body["segments"]) == 1
    assert body["segments"][0]["startMs"] == 0
    assert body["segments"][0]["endMs"] == 100
    # Deterministic for identical audio.
    again = client.post("/internal/v1/execute", json=_execute(), headers=_auth())
    assert again.json()["transcript"] == body["transcript"]


def test_execute_idempotent_replay_ignores_request_id() -> None:
    key = str(uuid.uuid4())
    first = {**_execute(), "idempotencyKey": key}
    replay = {
        **_execute(),
        "requestId": str(uuid.uuid4()),
        "idempotencyKey": key,
    }

    first_response = client.post("/internal/v1/execute", json=first, headers=_auth())
    replay_response = client.post("/internal/v1/execute", json=replay, headers=_auth())

    assert first_response.status_code == replay_response.status_code == 200
    assert first_response.json() == replay_response.json()


def test_execute_idempotency_conflict_does_not_return_cached_transcript() -> None:
    key = str(uuid.uuid4())
    first = {**_execute(), "idempotencyKey": key}
    changed = {**_execute(locale="fr"), "requestId": str(uuid.uuid4()), "idempotencyKey": key}

    assert client.post("/internal/v1/execute", json=first, headers=_auth()).status_code == 200
    response = client.post("/internal/v1/execute", json=changed, headers=_auth())

    assert response.status_code == 409
    assert response.json() == {"detail": "idempotency_conflict"}
    assert "transcript" not in response.json()


def test_real_execute_idempotency_conflict_does_not_return_cached_transcript(monkeypatch) -> None:
    key = str(uuid.uuid4())
    monkeypatch.setattr(
        app_module,
        "settings",
        replace(
            app_module.settings,
            fake_engine=False,
            backend="remote-endpoint",
            cloud_url="https://example.test",
            cloud_api_key="local-test-key",
            privacy_mode="policy-controlled",
            model_device="cpu",
        ),
    )
    result = TranscriptResult(
        transcript="real transcript",
        revision=1,
        is_final=True,
        locale="en",
        duration_ms=100,
        segments=[(0, 100, "real transcript")],
    )
    monkeypatch.setattr(app_module, "_execute_real_routed", lambda *args: (result, "cloud", False))
    first = {**_execute(), "idempotencyKey": key}
    changed = {
        **_execute(locale="fr"),
        "requestId": str(uuid.uuid4()),
        "idempotencyKey": key,
    }

    first_response = client.post("/internal/v1/execute", json=first, headers=_auth())
    response = client.post("/internal/v1/execute", json=changed, headers=_auth())

    assert first_response.status_code == 200
    assert first_response.json()["transcript"] == "real transcript"
    assert response.status_code == 409
    assert response.json() == {"detail": "idempotency_conflict"}


def test_execute_concurrent_idempotent_duplicates_run_once(monkeypatch) -> None:
    key = str(uuid.uuid4())
    body = {**_execute(), "idempotencyKey": key}
    started = threading.Barrier(2)
    executing = threading.Event()
    release = threading.Event()
    count = 0
    count_lock = threading.Lock()
    original = app_module.engine.transcribe

    def slow_transcribe(*args):
        nonlocal count
        with count_lock:
            count += 1
        executing.set()
        assert release.wait(5)
        return original(*args)

    monkeypatch.setattr(app_module.engine, "transcribe", slow_transcribe)

    def submit():
        started.wait(timeout=5)
        return client.post("/internal/v1/execute", json=body, headers=_auth())

    with ThreadPoolExecutor(max_workers=2) as executor:
        first = executor.submit(submit)
        second = executor.submit(submit)
        assert executing.wait(5)
        time.sleep(0.05)
        release.set()
        first_response = first.result(timeout=5)
        second_response = second.result(timeout=5)

    assert first_response.status_code == second_response.status_code == 200
    assert first_response.json() == second_response.json()
    assert count == 1


def test_execute_rejects_bad_wav() -> None:
    body = _execute(audioBase64=base64.b64encode(b"junk" * 32).decode("ascii"))
    response = client.post("/internal/v1/execute", json=body, headers=_auth())
    assert response.status_code == 400
    assert response.json()["detail"] == "invalid_request"


def test_execute_rejects_codec_mismatch() -> None:
    body = _execute(mimeType="audio/L16", sampleRateHz=8_000)
    response = client.post("/internal/v1/execute", json=body, headers=_auth())
    assert response.status_code == 400


def test_partials_only_when_supported() -> None:
    body = _execute(partialsRequested=True)
    response = client.post("/internal/v1/execute", json=body, headers=_auth())
    assert response.status_code == 503
    assert response.json()["detail"] == "capability_unavailable"


def test_strict_local_blocks_remote_stt() -> None:
    app_module.settings = _settings(backend="remote-endpoint")
    caps = client.get("/internal/v1/capabilities", headers=_auth()).json()
    assert caps["remoteBlocked"] is True
    response = client.post("/internal/v1/execute", json=_execute(), headers=_auth())
    assert response.status_code == 403
    assert response.json()["detail"] == "privacy_blocked"


def test_local_model_without_manifest_unavailable(tmp_path, monkeypatch) -> None:
    monkeypatch.setattr(
        app_module, "settings", _settings(backend="local-model", model_dir=str(tmp_path))
    )
    assert client.get("/health/ready").status_code == 503
    response = client.post("/internal/v1/execute", json=_execute(), headers=_auth())
    assert response.status_code == 503
    assert response.json()["detail"] == "model_unavailable"


def test_task_lifecycle_claim_complete_fail() -> None:
    claim = client.post("/internal/v1/tasks/claim", json={}, headers=_auth()).json()
    complete = client.post(
        f"/internal/v1/tasks/{claim['taskId']}/complete",
        json={"leaseId": claim["leaseId"]},
        headers=_auth(),
    )
    assert complete.json()["state"] == "completed"
    # Terminal-once.
    assert (
        client.post(
            f"/internal/v1/tasks/{claim['taskId']}/fail",
            json={"leaseId": claim["leaseId"], "error": "late"},
            headers=_auth(),
        ).status_code
        == 409
    )
    other = client.post("/internal/v1/tasks/claim", json={}, headers=_auth()).json()
    heartbeat = client.post(
        f"/internal/v1/tasks/{other['taskId']}/heartbeat",
        json={"leaseId": other["leaseId"]},
        headers=_auth(),
    )
    assert heartbeat.status_code == 200
    fail = client.post(
        f"/internal/v1/tasks/{other['taskId']}/fail",
        json={"leaseId": other["leaseId"], "error": "decode-error"},
        headers=_auth(),
    )
    assert fail.json()["state"] == "failed"
    assert (
        client.post(
            f"/internal/v1/tasks/{uuid.uuid4()}/heartbeat",
            json={"leaseId": str(uuid.uuid4())},
            headers=_auth(),
        ).status_code
        == 404
    )


@pytest.mark.parametrize(
    "raw",
    [
        "Bearer t\u00f6k\u00e9n".encode("latin-1"),
        "Bearer t\u00f6k\u00e9n".encode("utf-8"),
        b"Bearer ",
        b"Bearer " + b"x" * 70_000,
    ],
)
def test_non_ascii_empty_or_oversized_bearer_is_unauthorized(monkeypatch, raw) -> None:
    del monkeypatch
    response = client.get("/internal/v1/capabilities", headers={"Authorization": raw})
    assert response.status_code == 401
    assert response.json() == {"detail": "unauthorized"}
