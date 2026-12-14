"""Regression tests for transcription claim expiry reclamation (VI-12) and compose init/opt-out (VI-11)."""

from __future__ import annotations

import dataclasses
from pathlib import Path
import uuid

from fastapi.testclient import TestClient

import openconnect_transcription.app as app_module

AUTH = {"Authorization": "Bearer test-transcription-token"}


def test_transcription_worker_reaps_expired_claims_and_reclaims_capacity(monkeypatch) -> None:
    """VI-12: expired claim must free admission slot in a 1-slot transcription worker."""
    app_module._tasks.clear()
    monkeypatch.setattr(
        app_module,
        "settings",
        dataclasses.replace(
            app_module.settings,
            worker_token="test-transcription-token",
            max_tasks=1,
        ),
    )

    now = 2_000_000
    monkeypatch.setattr(app_module, "_now_ms", lambda: now)

    tc = TestClient(app_module.app)
    first = tc.post("/internal/v1/tasks/claim", headers=AUTH, json={"taskId": str(uuid.uuid4()), "leaseMs": 1000})
    assert first.status_code == 200

    blocked = tc.post("/internal/v1/tasks/claim", headers=AUTH, json={"taskId": str(uuid.uuid4()), "leaseMs": 1000})
    assert blocked.status_code == 429

    # Advance past expiry -> claim is reaped and slot reclaimed.
    now = 2_002_000
    reclaimed = tc.post("/internal/v1/tasks/claim", headers=AUTH, json={"taskId": str(uuid.uuid4()), "leaseMs": 1000})
    assert reclaimed.status_code == 200


def test_transcription_compose_preserves_manifest_and_honors_empty_url_opt_out() -> None:
    """VI-11: standalone compose must not write fake placeholder manifest or clobber empty URLs."""
    compose_path = Path(__file__).resolve().parents[2] / "compose.yaml"
    content = compose_path.read_text(encoding="utf-8")
    assert '"modelId":"none"' not in content
    assert "${OC_TRANSCRIPTION_REALTIME_URL-wss://api.meta.ai/v1/asr/realtime}" in content
    assert "${OC_TRANSCRIPTION_FILE_URL-https://api.meta.ai/v1/asr/transcribe}" in content
    assert "${OC_TRANSCRIPTION_FILE_URL:-" not in content
    assert "${TRANSCRIPTION_BACKEND:-local-fake}" not in content
