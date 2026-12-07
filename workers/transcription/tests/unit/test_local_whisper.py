import dataclasses
import base64
import hashlib
from types import SimpleNamespace

import faster_whisper
import pytest
from fastapi.testclient import TestClient

import openconnect_transcription.app as app_module
from openconnect_transcription.engine import local_whisper
from openconnect_transcription.engine.audio import ValidatedAudio
from openconnect_transcription.runtime_cache import RuntimeModelAsset, RuntimeModelCacheManager, RuntimeModelManifest


@pytest.fixture
def provisioned(tmp_path, monkeypatch):
    files = {"model.bin": b"weights", "config.json": b"{}", "tokenizer.json": b"{}",
             "preprocessor_config.json": b"{}"}
    manifest = RuntimeModelManifest(workerKind="transcription", modelId="local/whisper", immutableRevision="v1",
        license="mit", assets=[RuntimeModelAsset(relativePath=name, sha256=hashlib.sha256(data).hexdigest(),
        sizeBytes=len(data)) for name, data in files.items()])
    (tmp_path / "model-manifest.json").write_text(manifest.model_dump_json(), encoding="utf-8")
    manager = RuntimeModelCacheManager(tmp_path, "transcription")
    result = manager.provision_or_verify(manifest, asset_fetcher=lambda asset, target: target.write_bytes(files[asset.relativePath]))
    assert result.ready
    cfg = dataclasses.replace(app_module.settings, backend="local-model", fake_engine=False, model_dir=str(tmp_path),
                              model_id="local/whisper", model_revision="v1", model_device="cpu", cloud_url=None)
    monkeypatch.setattr(local_whisper, "_loaded_key", None)
    monkeypatch.setattr(local_whisper, "_loaded_model", None)
    return cfg, result.revision_dir


def test_verified_local_model_is_loaded_offline_and_transcribes(provisioned, monkeypatch):
    cfg, _ = provisioned
    calls = []

    class Model:
        def __init__(self, path, **options):
            calls.append((path, options))

        def transcribe(self, audio, **options):
            assert len(audio) == 1600
            assert options["language"] == "en"
            return iter([SimpleNamespace(start=0.0, end=0.1, text=" hello ")]), None

    monkeypatch.setattr(faster_whisper, "WhisperModel", Model)
    model = local_whisper.load_model(cfg, "cpu")
    assert model is not None
    assert calls[0][1]["local_files_only"] is True
    audio = ValidatedAudio(b"\0\0" * 1600, "audio/pcm", 16000, 1, 16, 100)
    assert local_whisper.transcribe(model, audio, "en-US").transcript == "hello"
    assert local_whisper.load_model(cfg, "cpu") is model
    assert len(calls) == 1


def test_fallback_uses_its_own_verified_model_identity(provisioned, monkeypatch):
    cfg, _ = provisioned
    cfg = dataclasses.replace(cfg, model_id="muse-voice-transcribe-1.0", model_revision="meta-v1",
                              local_model_id="local/whisper", local_model_revision="v1")
    monkeypatch.setattr(faster_whisper, "WhisperModel", lambda *args, **kwargs: object())
    assert local_whisper.load_model(cfg, "cpu") is not None
    assert local_whisper.load_model(dataclasses.replace(cfg, local_model_revision="wrong"), "cpu") is None


@pytest.mark.parametrize("rate,channels", [(8000, 1), (16000, 2), (24000, 1), (48000, 2)])
def test_audio_is_resampled_to_mono_16khz(rate, channels):
    class Model:
        def transcribe(self, audio, **options):
            assert len(audio) == 1600
            return iter([SimpleNamespace(start=0.0, end=0.1, text="hello")]), None

    audio = ValidatedAudio(b"\0\0" * (rate // 10) * channels, "audio/pcm", rate, channels, 16, 100)
    assert local_whisper.transcribe(Model(), audio, "en").transcript == "hello"


def test_tampered_model_is_unavailable_even_after_loading(provisioned, monkeypatch):
    cfg, revision = provisioned
    monkeypatch.setattr(faster_whisper, "WhisperModel", lambda *args, **kwargs: object())
    assert local_whisper.load_model(cfg, "cpu") is not None
    (revision / "assets" / "tokenizer.json").write_text("tampered", encoding="utf-8")
    assert local_whisper.load_model(cfg, "cpu") is None


def test_unverified_extra_model_file_is_rejected(provisioned, monkeypatch):
    cfg, revision = provisioned
    monkeypatch.setattr(faster_whisper, "WhisperModel", lambda *args, **kwargs: object())
    (revision / "assets" / "extra.json").write_text("{}", encoding="utf-8")
    assert local_whisper.load_model(cfg, "cpu") is None


def test_local_api_executes_verified_adapter(provisioned, monkeypatch):
    cfg, _ = provisioned

    class Model:
        def __init__(self, path, **options):
            pass

        def transcribe(self, audio, **options):
            return iter([SimpleNamespace(start=0.0, end=0.1, text="spoken text")]), None

    monkeypatch.setattr(faster_whisper, "WhisperModel", Model)
    monkeypatch.setattr(app_module, "settings", dataclasses.replace(cfg, worker_token="local-token"))
    client = TestClient(app_module.app)
    assert client.get("/health/ready").status_code == 200
    response = client.post("/internal/v1/execute", headers={"Authorization": "Bearer local-token"}, json={
        "schemaVersion": "openconnect.v1", "requestId": "123e4567-e89b-42d3-a456-426614174000",
        "input": {"audioBase64": base64.b64encode(b"\0\0" * 1600).decode(), "mimeType": "audio/pcm",
                  "sampleRateHz": 16000, "channels": 1, "bitsPerSample": 16, "durationMs": 100, "locale": "en"},
    })
    assert response.status_code == 200
    assert response.json()["transcript"] == "spoken text"


def test_audio_inspection_requires_local_real_model_and_binds_audio(provisioned, monkeypatch):
    cfg, _ = provisioned

    class Model:
        def __init__(self, path, **options):
            pass

        def transcribe(self, audio, **options):
            return iter([SimpleNamespace(start=0.0, end=0.1, text="spoken text")]), None

    monkeypatch.setattr(faster_whisper, "WhisperModel", Model)
    cfg = dataclasses.replace(cfg, worker_token="local-token")
    monkeypatch.setattr(app_module, "settings", cfg)
    client = TestClient(app_module.app)
    audio = b"\0\0" * 2400
    body = {"schemaVersion": "openconnect.v1", "requestId": "123e4567-e89b-42d3-a456-426614174000",
            "input": {"audioBase64": base64.b64encode(audio).decode(), "mimeType": "audio/pcm",
                      "sampleRateHz": 24000, "channels": 1, "bitsPerSample": 16, "durationMs": 100, "locale": "en"}}
    url = "/internal/v1/audio-inspection/transcribe"
    assert client.post(url, json=body).status_code == 401
    headers = {"Authorization": "Bearer local-token"}
    readiness = client.get("/internal/v1/audio-inspection/ready", headers=headers)
    assert readiness.status_code == 200
    assert len(readiness.json()["modelFingerprint"]) == 64
    assert 24000 in readiness.json()["sampleRatesHz"]
    assert readiness.json()["maxAudioBytes"] == cfg.max_audio_bytes
    assert readiness.json()["maxDurationMs"] == cfg.max_duration_ms
    result = client.post(url, headers=headers, json=body)
    assert result.status_code == 200
    assert result.headers["cache-control"] == "no-store"
    assert result.json()["audioSha256"] == hashlib.sha256(audio).hexdigest()
    assert result.json()["modelFingerprint"] == readiness.json()["modelFingerprint"]
    assert result.json()["transcript"] == "spoken text"
    assert client.post(url, headers={**headers, "Content-Type": "application/json"},
                       content='{"schemaVersion":"openconnect.v1","schemaVersion":"openconnect.v1"}').status_code == 400
    assert client.post(url, headers={**headers, "Content-Encoding": "gzip"}, json=body).status_code == 415
    assert client.post(url, headers={**headers, "Content-Length": "8002049"}, json=body).status_code == 413
    for changed in (
        dataclasses.replace(cfg, fake_engine=True),
        dataclasses.replace(cfg, cloud_url="https://provider.example", cloud_api_key=None, local_fallback_enabled=False),
    ):
        monkeypatch.setattr(app_module, "settings", changed)
        assert client.post(url, headers=headers, json=body).status_code == 503
        assert client.get("/internal/v1/audio-inspection/ready", headers=headers).status_code == 503


def test_audio_inspection_supports_cloud_first_with_local_fallback(provisioned, monkeypatch):
    from openconnect_transcription import cloud as cloud_module
    from openconnect_transcription.audio_inspection import cloud_model_fingerprint
    from openconnect_transcription.provider_failover import CircuitBreakerConfig, ProviderFailoverManager

    cfg, _ = provisioned

    class Model:
        def __init__(self, path, **options):
            pass

        def transcribe(self, audio, **options):
            return iter([SimpleNamespace(start=0.0, end=0.1, text="local fallback text")]), None

    monkeypatch.setattr(faster_whisper, "WhisperModel", Model)
    monkeypatch.setattr(
        app_module,
        "failover_manager",
        ProviderFailoverManager(config=CircuitBreakerConfig(failure_threshold=3, recovery_timeout_s=30.0)),
    )
    cloud_url = "https://api.meta.ai/v1/asr/transcribe"
    cloud_cfg = dataclasses.replace(
        cfg,
        worker_token="cloud-token",
        backend="remote-endpoint",
        privacy_mode="policy-controlled",
        cloud_url=cloud_url,
        cloud_api_key="test-key",
        route_order=cloud_module.CLOUD_FIRST,
        model_id="muse-voice-transcribe-1.0",
        model_revision="muse-voice-transcribe-1.0-v1",
        local_fallback_enabled=True,
        local_model_id=cfg.model_id,
        local_model_revision=cfg.model_revision,
    )
    monkeypatch.setattr(app_module, "settings", cloud_cfg)
    client = TestClient(app_module.app)
    headers = {"Authorization": "Bearer cloud-token"}
    audio = b"\0\0" * 2400
    body = {
        "schemaVersion": "openconnect.v1",
        "requestId": "123e4567-e89b-42d3-a456-426614174000",
        "input": {
            "audioBase64": base64.b64encode(audio).decode(),
            "mimeType": "audio/pcm",
            "sampleRateHz": 24000,
            "channels": 1,
            "bitsPerSample": 16,
            "durationMs": 100,
            "locale": "en",
        },
    }
    expected_cloud_fp = cloud_model_fingerprint(
        cloud_cfg.transcription_provider,
        "muse-voice-transcribe-1.0",
        "muse-voice-transcribe-1.0-v1",
        cloud_url,
    )
    readiness = client.get("/internal/v1/audio-inspection/ready", headers=headers)
    assert readiness.status_code == 200
    assert readiness.json()["modelId"] == "muse-voice-transcribe-1.0"
    assert readiness.json()["modelRevision"] == "muse-voice-transcribe-1.0-v1"
    assert readiness.json()["modelFingerprint"] == expected_cloud_fp

    monkeypatch.setattr(
        cloud_module,
        "post_multipart",
        lambda **kwargs: {"transcript": "cloud spoken text", "revision": 1},
    )
    cloud_result = client.post("/internal/v1/audio-inspection/transcribe", headers=headers, json=body)
    assert cloud_result.status_code == 200
    assert cloud_result.json()["transcript"] == "cloud spoken text"
    assert cloud_result.json()["modelId"] == "muse-voice-transcribe-1.0"
    assert cloud_result.json()["modelFingerprint"] == expected_cloud_fp
    assert cloud_result.json()["audioSha256"] == hashlib.sha256(audio).hexdigest()

    def failing_cloud(**kwargs):
        raise cloud_module.CloudLegFailed("upstream timeout", retryable=True, status_code=503)

    monkeypatch.setattr(cloud_module, "post_multipart", failing_cloud)
    fallback_result = client.post("/internal/v1/audio-inspection/transcribe", headers=headers, json=body)
    assert fallback_result.status_code == 200
    assert fallback_result.json()["transcript"] == "local fallback text"
    assert fallback_result.json()["modelId"] == cfg.model_id
    assert fallback_result.json()["modelRevision"] == cfg.model_revision
    assert len(fallback_result.json()["modelFingerprint"]) == 64
    assert fallback_result.json()["modelFingerprint"] != expected_cloud_fp

    # Without local fallback enabled, retryable cloud failure fails closed with 503.
    monkeypatch.setattr(app_module, "settings", dataclasses.replace(cloud_cfg, local_fallback_enabled=False))
    assert client.post("/internal/v1/audio-inspection/transcribe", headers=headers, json=body).status_code == 503
