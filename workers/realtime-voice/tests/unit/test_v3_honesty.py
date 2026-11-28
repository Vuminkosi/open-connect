"""V3 honesty regressions for realtime-voice advisory observation role."""

from __future__ import annotations

import dataclasses

from fastapi.testclient import TestClient

import openconnect_realtime_voice.app as app_module

AUTH = {"Authorization": "Bearer test-rtv-token"}


def test_realtime_voice_never_advertises_local_vad_or_real_synthesis(monkeypatch) -> None:
    monkeypatch.setattr(
        app_module,
        "settings",
        dataclasses.replace(
            app_module.settings,
            worker_token="test-rtv-token",
            fake_engine=False,
            orchestration_only=False,
        ),
    )

    client = TestClient(app_module.app)
    ready = client.get("/health/ready")
    assert ready.status_code == 200
    ready_body = ready.json()
    assert ready_body["role"] == "advisory-observation"
    assert ready_body["synthesisSupported"] is False
    assert "voice.local-vad" not in ready_body["capabilities"]
    assert "voice.fake-chunks" not in ready_body["capabilities"]
    assert "voice.observe" in ready_body["capabilities"]

    caps = client.get("/internal/v1/capabilities", headers=AUTH)
    assert caps.status_code == 200
    caps_body = caps.json()
    assert caps_body["role"] == "advisory-observation"
    assert caps_body["synthesisSupported"] is False
    assert "voice.local-vad" not in caps_body["capabilities"]
