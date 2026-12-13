"""Unit and contract tests for Slice 2: Meta-First Muse Voice Transcribe & Provider Failover."""

from __future__ import annotations

import asyncio
import base64
import dataclasses
import json
import struct
from types import SimpleNamespace
import uuid

import pytest
from fastapi.testclient import TestClient

import openconnect_transcription.app as app_module
from openconnect_transcription import cloud as cloud_module
from openconnect_transcription import realtime, realtime_local, realtime_v2
from openconnect_transcription.app import app
from openconnect_transcription.config import (
    DEFAULT_TRANSCRIPTION_FILE_URL,
    DEFAULT_TRANSCRIPTION_MODEL_ID,
    DEFAULT_TRANSCRIPTION_PROVIDER,
    DEFAULT_TRANSCRIPTION_REALTIME_URL,
    Settings,
)
from openconnect_transcription.engine import TranscriptResult
from openconnect_transcription.provider_failover import (
    CircuitBreakerConfig,
    EpochPinConflictError,
    LOCAL_PROVIDER_ID,
    META_PROVIDER_ID,
    ProviderFailoverManager,
)

client = TestClient(app)
AUTH = {"Authorization": "Bearer meta-test-token"}


def _make_wav(frames: int = 1600) -> str:
    frame_bytes = 2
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


def _execute_body(request_id: str | None = None) -> dict:
    return {
        "schemaVersion": "openconnect.v1",
        "requestId": request_id or str(uuid.uuid4()),
        "input": {
            "audioBase64": _make_wav(),
            "mimeType": "audio/wav",
            "sampleRateHz": 16_000,
            "channels": 1,
            "bitsPerSample": 16,
            "durationMs": 100,
            "locale": "en",
        },
    }


def _meta_only_settings(**overrides) -> Settings:
    base = Settings(
        worker_token="meta-test-token",
        backend="remote-endpoint",
        fake_engine=False,
        is_production=True,
        model_device="cpu",
        cloud_url=DEFAULT_TRANSCRIPTION_FILE_URL,
        cloud_api_key="meta-secret-api-key",
        route_order="cloud-first",
        cloud_timeout_ms=5000,
        privacy_zone="",
        privacy_mode="policy-controlled",
        model_id=DEFAULT_TRANSCRIPTION_MODEL_ID,
        model_revision=None,
        model_dir="/models",
        endpoint_url=None,
        max_audio_bytes=5_242_880,
        max_duration_ms=60_000,
        max_tasks=1_000,
        default_lease_ms=30_000,
        default_locale="en",
        transcription_provider=DEFAULT_TRANSCRIPTION_PROVIDER,
        transcription_mode="ENDPOINTING",
        transcription_realtime_url=DEFAULT_TRANSCRIPTION_REALTIME_URL,
        transcription_file_url=DEFAULT_TRANSCRIPTION_FILE_URL,
        local_fallback_enabled=False,
        meta_proxy_token="meta-egress-proxy-secret",
        realtime_reconnect_max_attempts=2,
        realtime_reconnect_backoff_ms=10,
    )
    return dataclasses.replace(base, **overrides)


def test_v1_realtime_uses_restricted_proxy_without_exposing_credentials(monkeypatch) -> None:
    calls = []
    token = "a" * 43

    class Upstream:
        async def __aenter__(self):
            return self

        async def __aexit__(self, *_):
            pass

        async def send(self, message):
            calls.append(("send", json.loads(message)))

        async def recv(self):
            return '{"sessionId":"fixture"}'

        async def close(self):
            pass

        def __aiter__(self):
            return self

        async def __anext__(self):
            await asyncio.sleep(60)
            raise StopAsyncIteration

    class Client:
        async def accept(self):
            pass

        async def send_text(self, value):
            calls.append(("ack", value))

        async def receive(self):
            return {"type": "websocket.disconnect"}

        async def close(self, **kwargs):
            calls.append(("close", kwargs))

    def connect(url, **kwargs):
        calls.append(("connect", url, kwargs))
        return Upstream()

    monkeypatch.setattr(realtime.websockets, "connect", connect)
    monkeypatch.setattr(realtime.cloud, "privacy_zone_strict", lambda: False)
    asyncio.run(realtime.proxy(Client(), _meta_only_settings(meta_proxy_token=token)))
    call = next(item for item in calls if item[0] == "connect")
    assert call[1] == DEFAULT_TRANSCRIPTION_REALTIME_URL
    assert call[2]["proxy"] == cloud_module.meta_proxy_url(token)
    handshake = next(item[1] for item in calls if item[0] == "send")
    assert handshake["authorization"]["accessToken"] == "Bearer meta-secret-api-key"
    assert next(item[1] for item in calls if item[0] == "ack") == '{"sessionId":"fixture"}'


def test_v1_realtime_never_connects_when_audio_egress_is_blocked(monkeypatch) -> None:
    calls = []

    class Client:
        async def accept(self):
            pass

        async def close(self, **kwargs):
            calls.append(kwargs)

    def connect(*args, **kwargs):
        raise AssertionError("blocked audio must not reach any provider")

    monkeypatch.setattr(realtime.websockets, "connect", connect)
    monkeypatch.setattr(realtime.cloud, "privacy_zone_strict", lambda: True)
    asyncio.run(realtime.proxy(Client(), _meta_only_settings(meta_proxy_token="a" * 43)))
    assert calls == [{"code": 1008, "reason": "privacy_blocked"}]


def test_v1_realtime_rejects_other_proxy_destinations_without_connecting(monkeypatch) -> None:
    calls = []

    class Client:
        async def accept(self):
            pass

        async def close(self, **kwargs):
            calls.append(kwargs)

    def connect(*args, **kwargs):
        raise AssertionError("unapproved destination must not be contacted")

    monkeypatch.setattr(realtime.websockets, "connect", connect)
    monkeypatch.setattr(realtime.cloud, "privacy_zone_strict", lambda: False)
    settings = _meta_only_settings(meta_proxy_token="a" * 43, transcription_realtime_url="wss://other.example/asr")
    asyncio.run(realtime.proxy(Client(), settings))
    assert calls == [{"code": 1013, "reason": "provider_unavailable"}]


# --- 1. Meta-First Config & Secret Files ------------------------------------


def test_meta_first_defaults_and_secret_file_loading(monkeypatch, tmp_path) -> None:
    for var in (
        "OC_TRANSCRIPTION_PROVIDER",
        "OC_TRANSCRIPTION_MODEL",
        "TRANSCRIPTION_MODEL_ID",
        "OC_TRANSCRIPTION_REALTIME_URL",
        "OC_TRANSCRIPTION_FILE_URL",
        "TRANSCRIPTION_CLOUD_URL",
        "TRANSCRIPTION_CLOUD_API_KEY",
        "OC_TRANSCRIPTION_META_API_KEY_FILE",
        "OC_TRANSCRIPTION_META_PROXY_TOKEN_FILE",
        "OC_TRANSCRIPTION_LOCAL_FALLBACK_ENABLED",
        "OC_WORKER_ENGINE",
        "OPENCONNECT_FAKE_ENGINE",
    ):
        monkeypatch.delenv(var, raising=False)

    api_key_file = tmp_path / "meta_api_key"
    api_key_file.write_text("file-mounted-meta-key\n", encoding="utf-8")
    proxy_token_file = tmp_path / "meta_proxy_token"
    proxy_token_file.write_text("file-mounted-proxy-token\n", encoding="utf-8")

    monkeypatch.setenv("OC_TRANSCRIPTION_META_API_KEY_FILE", str(api_key_file))
    monkeypatch.setenv("OC_TRANSCRIPTION_META_PROXY_TOKEN_FILE", str(proxy_token_file))

    cfg = Settings.from_environment()
    assert cfg.transcription_provider == "meta-model-api"
    assert cfg.model_id == "muse-voice-transcribe-1.0"
    assert cfg.transcription_realtime_url == "wss://api.meta.ai/v1/asr/realtime"
    assert cfg.transcription_file_url == "https://api.meta.ai/v1/asr/transcribe"
    assert cfg.cloud_url == "https://api.meta.ai/v1/asr/transcribe"
    assert cfg.cloud_api_key == "file-mounted-meta-key"
    assert cfg.meta_proxy_token == "file-mounted-proxy-token"
    assert cfg.local_fallback_enabled is False
    assert cfg.local_model_permitted is False


def test_missing_or_empty_secret_file_fails_closed(monkeypatch, tmp_path) -> None:
    monkeypatch.delenv("TRANSCRIPTION_CLOUD_API_KEY", raising=False)
    monkeypatch.setenv("OC_TRANSCRIPTION_META_API_KEY_FILE", str(tmp_path / "nonexistent"))
    with pytest.raises(cloud_module.CloudConfigError):
        Settings.from_environment()

    empty_file = tmp_path / "empty_key"
    empty_file.write_text("   \n", encoding="utf-8")
    monkeypatch.setenv("OC_TRANSCRIPTION_META_API_KEY_FILE", str(empty_file))
    with pytest.raises(cloud_module.CloudConfigError):
        Settings.from_environment()


# --- 2. Meta-Only Startup: Zero Faster Whisper Load -------------------------


def test_meta_only_startup_never_loads_faster_whisper(monkeypatch) -> None:
    cfg = _meta_only_settings()
    monkeypatch.setattr(app_module, "settings", cfg)

    def _forbid_whisper_load(*_args, **_kwargs):
        raise AssertionError("Faster Whisper must NEVER be loaded in Meta-only mode")

    monkeypatch.setattr(app_module.local_whisper, "load_model", _forbid_whisper_load)
    monkeypatch.setattr(realtime_local.local_whisper, "load_model", _forbid_whisper_load)

    captured_kwargs: dict = {}

    def _mock_post(**kwargs):
        captured_kwargs.update(kwargs)
        return {"transcript": "hello from muse batch"}

    monkeypatch.setattr(cloud_module, "post_multipart", _mock_post)

    ready_resp = client.get("/health/ready")
    assert ready_resp.status_code == 200
    ready = ready_resp.json()
    assert ready["status"] == "ready"
    assert ready["transcriptionProvider"] == "meta-model-api"
    assert ready["transcriptionModel"] == "muse-voice-transcribe-1.0"
    assert ready["localFallbackEnabled"] is False
    assert ready["cloudAvailable"] is True
    assert ready["localAvailable"] is False
    assert "meta-secret-api-key" not in ready_resp.text
    assert "meta-egress-proxy-secret" not in ready_resp.text

    caps_resp = client.get("/internal/v1/capabilities", headers=AUTH)
    assert caps_resp.status_code == 200
    caps = caps_resp.json()
    assert caps["streamingRealtime"]["enabled"] is True
    assert caps["streamingRealtime"]["primaryProvider"] == "cloud-muse"
    assert caps["streamingRealtime"]["fallbackAvailable"] is False
    assert caps["streamingLocal"]["enabled"] is False
    assert "meta-secret-api-key" not in caps_resp.text
    assert "meta-egress-proxy-secret" not in caps_resp.text

    exec_resp = client.post("/internal/v1/execute", json=_execute_body(), headers=AUTH)
    assert exec_resp.status_code == 200
    body = exec_resp.json()
    assert body["transcript"] == "hello from muse batch"
    assert body["executedProvider"] == "meta-model-api"
    assert body["fallbackUsed"] is False
    assert body["modelId"] == "muse-voice-transcribe-1.0"
    assert captured_kwargs["url"] == "https://api.meta.ai/v1/asr/transcribe"
    assert captured_kwargs["proxy_token"] == "meta-egress-proxy-secret"
    req_field = json.loads(captured_kwargs["fields"]["request"])
    assert req_field["model"] == "muse-voice-transcribe-1.0"


# --- 3. Circuit Breaker & Provider Failover ---------------------------------


def test_circuit_breaker_closed_open_half_open_closed_transitions() -> None:
    now = [100.0]
    mgr = ProviderFailoverManager(
        config=CircuitBreakerConfig(failure_threshold=2, recovery_timeout_s=15.0, half_open_max_probes=1),
        clock=lambda: now[0],
    )

    assert mgr.circuit_state(META_PROVIDER_ID) == "closed"
    assert mgr.allow_request(META_PROVIDER_ID) is True

    assert mgr.record_failure(META_PROVIDER_ID, "http-503") == "closed"
    assert mgr.record_failure(META_PROVIDER_ID, "http-429") == "open"
    assert mgr.allow_request(META_PROVIDER_ID) is False

    # Advance past recovery timeout -> half_open allows exactly one probe
    now[0] += 16.0
    assert mgr.circuit_state(META_PROVIDER_ID) == "half_open"
    assert mgr.allow_request(META_PROVIDER_ID) is True
    assert mgr.allow_request(META_PROVIDER_ID) is False

    # Probe succeeds -> circuit closes
    mgr.record_success(META_PROVIDER_ID)
    assert mgr.circuit_state(META_PROVIDER_ID) == "closed"
    assert mgr.allow_request(META_PROVIDER_ID) is True


def test_epoch_pinning_prevents_split_epoch_provider_switch() -> None:
    mgr = ProviderFailoverManager()
    assert mgr.pin_epoch("sess-1:cap-1:3", META_PROVIDER_ID) == META_PROVIDER_ID
    # Re-pinning same provider is idempotent
    assert mgr.pin_epoch("sess-1:cap-1:3", META_PROVIDER_ID) == META_PROVIDER_ID
    # Switching provider mid-epoch raises EpochPinConflictError
    with pytest.raises(EpochPinConflictError):
        mgr.pin_epoch("sess-1:cap-1:3", LOCAL_PROVIDER_ID)
    mgr.release_epoch("sess-1:cap-1:3")
    assert mgr.get_pinned_provider("sess-1:cap-1:3") is None


@pytest.mark.parametrize("status_code", [429, 503])
def test_batch_fallback_on_429_and_5xx_only_when_local_fallback_enabled(
    monkeypatch, status_code: int
) -> None:
    cfg = _meta_only_settings(backend="local-model", local_fallback_enabled=True)
    monkeypatch.setattr(app_module, "settings", cfg)
    monkeypatch.setattr(
        app_module.engine_mode,
        "device_info",
        lambda *_a, **_kw: SimpleNamespace(gpu_required_missing=False, effective="cpu"),
    )
    monkeypatch.setattr(app_module.local_whisper, "load_model", lambda *_: object())
    monkeypatch.setattr(
        app_module.local_whisper,
        "transcribe",
        lambda _m, audio, locale: TranscriptResult(
            transcript="local whisper fallback transcript",
            revision=1,
            is_final=True,
            locale=locale,
            duration_ms=audio.duration_ms,
            segments=[(0, audio.duration_ms, "local whisper fallback transcript")],
        ),
    )

    def _failing_cloud(**_kwargs):
        raise cloud_module.CloudLegFailed(
            f"cloud status {status_code}",
            status_code=status_code,
            retryable=True,
        )

    monkeypatch.setattr(cloud_module, "post_multipart", _failing_cloud)

    resp = client.post("/internal/v1/execute", json=_execute_body(), headers=AUTH)
    assert resp.status_code == 200
    body = resp.json()
    assert body["transcript"] == "local whisper fallback transcript"
    assert body["executedProvider"] == LOCAL_PROVIDER_ID
    assert body["fallbackUsed"] is True

    stats = client.get("/internal/v1/providers/stats", headers=AUTH).json()
    assert stats["totalFallbacks"] == 1
    assert stats["providers"][META_PROVIDER_ID]["failureCount"] == 1
    assert stats["providers"][LOCAL_PROVIDER_ID]["fallbackCount"] == 1
    assert stats["executedProviders"][LOCAL_PROVIDER_ID] == 1


@pytest.mark.parametrize("status_code", [401, 403])
def test_batch_does_not_fallback_on_terminal_auth_errors(monkeypatch, status_code: int) -> None:
    cfg = _meta_only_settings(backend="local-model", local_fallback_enabled=True)
    monkeypatch.setattr(app_module, "settings", cfg)
    local_called = False

    def _unexpected_local(*_args, **_kwargs):
        nonlocal local_called
        local_called = True
        raise AssertionError("Local fallback must NOT run on 401/403 auth errors")

    monkeypatch.setattr(app_module.local_whisper, "transcribe", _unexpected_local)

    def _auth_failed(**_kwargs):
        raise cloud_module.CloudLegFailed(
            f"auth error {status_code}",
            status_code=status_code,
            retryable=False,
        )

    monkeypatch.setattr(cloud_module, "post_multipart", _auth_failed)

    resp = client.post("/internal/v1/execute", json=_execute_body(), headers=AUTH)
    assert resp.status_code == 503
    assert local_called is False


# --- 4. Strict-Local / Local-Only Privacy Fail-Closed -----------------------


@pytest.mark.parametrize(
    "privacy_overrides,env_zone",
    [
        ({"privacy_mode": "strict-local", "backend": "remote-endpoint"}, ""),
        ({"privacy_mode": "local-only", "backend": "local-fake"}, ""),
        ({"privacy_zone": "strict-local", "backend": "local-fake"}, "strict-local"),
        ({"privacy_zone": "local-only", "backend": "local-fake"}, "local-only"),
    ],
)
def test_privacy_modes_never_transmit_external_audio(
    monkeypatch, privacy_overrides: dict, env_zone: str
) -> None:
    cfg = _meta_only_settings(**privacy_overrides)
    monkeypatch.setattr(app_module, "settings", cfg)
    if env_zone:
        monkeypatch.setenv("OC_PRIVACY_ZONE", env_zone)
    else:
        monkeypatch.delenv("OC_PRIVACY_ZONE", raising=False)

    def _forbid_egress(**_kwargs):
        raise AssertionError("External audio egress MUST be blocked under strict-local/local-only")

    monkeypatch.setattr(cloud_module, "post_multipart", _forbid_egress)
    monkeypatch.setattr(realtime_v2.websockets, "connect", _forbid_egress)

    resp = client.post("/internal/v1/execute", json=_execute_body(), headers=AUTH)
    assert resp.status_code in (403, 503)
    assert resp.json()["detail"] == "privacy_blocked"

    with client.websocket_connect("/internal/v2/realtime", headers=AUTH) as ws:
        with pytest.raises(Exception) as exc_info:
            ws.receive_json()
        assert getattr(exc_info.value, "code", None) == 1008
        assert getattr(exc_info.value, "reason", None) == "privacy_blocked"


# --- 5. Realtime v2 Bounded Reconnect with Backoff --------------------------


def test_realtime_v2_bounded_reconnect_with_exponential_backoff() -> None:
    async def scenario() -> None:
        cfg = _meta_only_settings(realtime_reconnect_max_attempts=2, realtime_reconnect_backoff_ms=50)
        mgr = ProviderFailoverManager(config=CircuitBreakerConfig(failure_threshold=5))
        attempts = 0
        sleeps: list[float] = []

        async def _fake_sleep(delay: float) -> None:
            sleeps.append(delay)

        async def _flaky_opener():
            nonlocal attempts
            attempts += 1
            if attempts < 3:
                raise ConnectionError("transient drop")
            return object(), object()

        cm, sock = await realtime_v2._open_muse_upstream_with_retry(
            cfg,
            opener=_flaky_opener,
            failover=mgr,
            sleep_fn=_fake_sleep,
        )
        assert cm is not None and sock is not None
        assert attempts == 3
        assert sleeps == [0.05, 0.1]
        snap = mgr.snapshot(
            primary_provider=META_PROVIDER_ID,
            fallback_provider=LOCAL_PROVIDER_ID,
            local_fallback_enabled=False,
        )
        assert snap["providers"][META_PROVIDER_ID]["failureCount"] == 2
        assert snap["providers"][META_PROVIDER_ID]["successCount"] == 1
        assert snap["providers"][META_PROVIDER_ID]["circuitState"] == "closed"

    asyncio.run(scenario())


def test_realtime_v2_does_not_retry_401_handshake_rejection() -> None:
    async def scenario() -> None:
        cfg = _meta_only_settings(realtime_reconnect_max_attempts=3, realtime_reconnect_backoff_ms=10)
        attempts = 0

        class _AuthRejected(Exception):
            status_code = 401

        async def _auth_opener():
            nonlocal attempts
            attempts += 1
            raise _AuthRejected("unauthorized")

        with pytest.raises(_AuthRejected):
            await realtime_v2._open_muse_upstream_with_retry(cfg, opener=_auth_opener)
        assert attempts == 1

    asyncio.run(scenario())


# --- 6. /internal/v1/providers/stats Endpoint -------------------------------


def test_provider_stats_endpoint_requires_auth_and_reports_health(monkeypatch) -> None:
    cfg = _meta_only_settings()
    monkeypatch.setattr(app_module, "settings", cfg)
    assert client.get("/internal/v1/providers/stats").status_code == 401
    resp = client.get("/internal/v1/providers/stats", headers=AUTH)
    assert resp.status_code == 200
    stats = resp.json()
    assert stats["worker"] == "transcription"
    assert stats["primaryProvider"] == META_PROVIDER_ID
    assert stats["fallbackProvider"] is None
    assert stats["localFallbackEnabled"] is False
    assert stats["providers"][META_PROVIDER_ID]["configured"] is True
    assert stats["providers"][META_PROVIDER_ID]["healthy"] is True
    assert stats["providers"][META_PROVIDER_ID]["circuitState"] == "closed"
    assert "meta-secret-api-key" not in resp.text
    assert "meta-egress-proxy-secret" not in resp.text
