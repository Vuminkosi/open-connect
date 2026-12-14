"""Private HTTP API for the local transcription worker."""

from __future__ import annotations

import hmac
import json
import logging
import struct
import os
import time
import uuid
from typing import Annotated, Any, Callable

from fastapi import Depends, FastAPI, Header, HTTPException, WebSocket, status
from openconnect_worker_common.idempotency import (
    IDEMPOTENCY_CONFLICT,
    IdempotencyCache,
    IdempotencyConflict,
    IdempotencyPendingTimeout,
    request_fingerprint,
)

from openconnect_transcription.config import Settings
from openconnect_transcription import cloud as cloud_module
from openconnect_transcription import engine_mode
from openconnect_transcription import realtime
from openconnect_transcription import realtime_local
from openconnect_transcription import realtime_v2
from openconnect_transcription import streaming_local
from openconnect_transcription.provider_failover import (
    CircuitBreakerConfig,
    FAKE_PROVIDER_ID,
    LOCAL_PROVIDER_ID,
    META_PROVIDER_ID,
    ProviderFailoverManager,
)
from openconnect_transcription.engine import (
    FakeTranscriptionEngine,
    TranscriptResult,
    advertised_capabilities,
    supported_sample_rates,
)
from openconnect_transcription.engine.audio import AudioValidationError, validate_audio
from openconnect_transcription.engine import local_whisper
from openconnect_transcription.audio_inspection import create_audio_inspection_router
from openconnect_transcription.schemas import (
    CapabilityResponse,
    ExecuteRequest,
    ExecuteResponse,
    StreamingLocalCapability,
    StreamingRealtimeCapability,
    TaskClaimRequest,
    TaskClaimResponse,
    TaskCompleteRequest,
    TaskFailRequest,
    TaskHeartbeatRequest,
    TaskHeartbeatResponse,
    TaskTerminalResponse,
    TranscriptSegment,
)

logger = logging.getLogger("openconnect_transcription")
app = FastAPI(title="OpenConnect Transcription Worker", docs_url=None, redoc_url=None)
settings = Settings.from_environment()
engine = FakeTranscriptionEngine()
failover_manager = ProviderFailoverManager(
    config=CircuitBreakerConfig(
        failure_threshold=settings.circuit_breaker_failure_threshold,
        recovery_timeout_s=settings.circuit_breaker_recovery_seconds,
    )
)

WORKER_VERSION = "0.1.0"

# In-memory broker state. Bounded; entries hold metadata only, never audio.
_tasks: dict[str, dict[str, Any]] = {}
_idempotency: IdempotencyCache[ExecuteResponse] = IdempotencyCache()


def _now_ms() -> int:
    return int(time.time() * 1000)


def _settings() -> Settings:
    return settings


def _execute_idempotently(
    request: ExecuteRequest, operation: Callable[[], ExecuteResponse]
) -> ExecuteResponse:
    key = str(request.idempotencyKey) if request.idempotencyKey else None
    if key is None:
        return operation()
    fingerprint = request_fingerprint(
        request.model_dump(mode="json", exclude={"requestId", "idempotencyKey"})
    )
    try:
        return _idempotency.execute(key, fingerprint, operation)
    except IdempotencyConflict as exc:
        raise HTTPException(
            status_code=status.HTTP_409_CONFLICT, detail=IDEMPOTENCY_CONFLICT
        ) from exc
    except IdempotencyPendingTimeout as exc:
        raise HTTPException(
            status_code=status.HTTP_409_CONFLICT, detail="idempotency_in_progress"
        ) from exc


def _failover() -> ProviderFailoverManager:
    return failover_manager


def _model_loaded(cfg: Settings) -> bool:
    if cfg.backend == "local-fake":
        return cfg.fake_engine
    if not cfg.fake_engine:
        if not cfg.local_model_permitted:
            return False
        info = engine_mode.device_info(cfg.model_device)
        return not info.gpu_required_missing and local_whisper.load_model(cfg, info.effective) is not None
    manifest = os.path.join(cfg.model_dir, "model-manifest.json")
    return os.path.isfile(manifest)


def authenticate(authorization: Annotated[str | None, Header()] = None) -> None:
    token = _settings().worker_token
    if token is None:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="worker unavailable"
        )
    supplied = authorization.removeprefix("Bearer ") if authorization else ""
    if (
        not authorization
        or not authorization.startswith("Bearer ")
        or not hmac.compare_digest(
        supplied.encode("utf-8", "surrogatepass"), token.encode("utf-8", "surrogatepass")
    )
    ):
        raise HTTPException(status_code=status.HTTP_401_UNAUTHORIZED, detail="unauthorized")


app.include_router(
    create_audio_inspection_router(
        _settings,
        authenticate,
        cloud_transcribe=lambda cfg, audio, request: _try_cloud_real(cfg, audio, request),
        failover=_failover,
    )
)


def _get_task(task_id: str) -> dict[str, Any]:
    try:
        return _tasks[task_id]
    except KeyError:
        raise HTTPException(
            status_code=status.HTTP_404_NOT_FOUND, detail="task_not_found"
        ) from None


def _require_live_lease(entry: dict[str, Any], lease_id: str) -> None:
    if entry["state"] in ("completed", "failed"):
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="conflict")
    if not hmac.compare_digest(
        str(entry["lease_id"]).encode("utf-8", "surrogatepass"),
        lease_id.encode("utf-8", "surrogatepass"),
    ):
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="conflict")
    if entry["lease_expires_at_ms"] <= _now_ms():
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="lease_expired")


@app.get("/health/live")
def live() -> dict[str, str]:
    return {"status": "live"}


@app.websocket("/internal/v1/realtime")
async def realtime_transcription(websocket: WebSocket) -> None:
    token = _settings().worker_token
    supplied = (websocket.headers.get("authorization") or "").removeprefix("Bearer ")
    if token is None or not hmac.compare_digest(
        supplied.encode("utf-8", "surrogatepass"), token.encode("utf-8", "surrogatepass")
    ):
        await websocket.close(code=1008, reason="unauthorized")
        return
    await realtime.proxy(websocket, _settings())


@app.websocket("/internal/v1/realtime/local")
async def local_realtime_transcription(websocket: WebSocket) -> None:
    token = _settings().worker_token
    authorization = websocket.headers.get("authorization") or ""
    if token is None or not authorization.startswith("Bearer ") or not hmac.compare_digest(
        authorization[7:].encode("utf-8", "surrogatepass"), token.encode("utf-8", "surrogatepass")
    ):
        await websocket.close(code=1008, reason="unauthorized")
        return
    await realtime_local.transcribe(websocket, _settings())


@app.websocket("/internal/v2/realtime")
async def realtime_v2_transcription(websocket: WebSocket) -> None:
    token = _settings().worker_token
    authorization = websocket.headers.get("authorization") or ""
    if token is None or not authorization.startswith("Bearer ") or not hmac.compare_digest(
        authorization[7:], token
    ):
        await websocket.close(code=1008, reason="unauthorized")
        return
    await realtime_v2.transcribe_v2(websocket, _settings(), failover=_failover())


@app.websocket("/internal/v2/realtime/local")
async def local_streaming_transcription(websocket: WebSocket) -> None:
    token = _settings().worker_token
    authorization = websocket.headers.get("authorization") or ""
    if token is None or not authorization.startswith("Bearer ") or not hmac.compare_digest(
        authorization[7:], token
    ):
        await websocket.close(code=1008, reason="unauthorized")
        return
    await streaming_local.transcribe_stream(websocket, _settings())


@app.get("/internal/v1/realtime/local/model-ready", dependencies=[Depends(authenticate)])
def local_realtime_model_ready() -> dict[str, bool]:
    """Report verified local model availability, without reserving a capture slot."""
    if realtime_local.load_local_model(_settings()) is None:
        raise HTTPException(status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable")
    return {"modelReady": True}


class _LocalLegUnavailable(RuntimeError):
    """Local leg cannot serve this request."""


def _is_external_egress_blocked(cfg: Settings) -> bool:
    return cfg.external_audio_forbidden or cloud_module.privacy_zone_strict()


def _cloud_provider_id(cfg: Settings) -> str:
    return cfg.transcription_provider or META_PROVIDER_ID


def _provider_stats_snapshot(cfg: Settings) -> dict[str, Any]:
    cloud_provider = _cloud_provider_id(cfg)
    cloud_ok = _cloud_leg_available(cfg)
    local_ok = _local_leg_available(cfg)
    primary = (
        cloud_provider
        if cfg.cloud_url is not None and cfg.route_order == cloud_module.CLOUD_FIRST
        else LOCAL_PROVIDER_ID
    )
    fallback = LOCAL_PROVIDER_ID if primary == cloud_provider else cloud_provider
    availability = {
        cloud_provider: cloud_ok,
        LOCAL_PROVIDER_ID: local_ok,
    }
    return _failover().snapshot(
        primary_provider=primary,
        fallback_provider=fallback,
        local_fallback_enabled=cfg.local_fallback_enabled,
        provider_availability=availability,
    )


def _routing_status(cfg: Settings) -> dict[str, object]:
    stats = _provider_stats_snapshot(cfg)
    return {
        "routeOrder": cfg.route_order,
        "cloudConfigured": cfg.cloud_url is not None,
        "cloudAvailable": _cloud_leg_available(cfg),
        "localAvailable": _local_leg_available(cfg),
        "localFallbackEnabled": cfg.local_fallback_enabled,
        "providerFailover": stats,
    }


def _cloud_leg_available(cfg: Settings) -> bool:
    return (
        cfg.cloud_url is not None
        and cfg.cloud_api_key is not None
        and cfg.model_id is not None
        and cfg.model_id != ""
        and not _is_external_egress_blocked(cfg)
    )


def _local_leg_available(cfg: Settings) -> bool:
    return cfg.local_model_permitted and _model_loaded(cfg)


def _ordered_legs(cfg: Settings) -> list[str]:
    if cfg.cloud_url is None:
        return ["local"]
    if _is_external_egress_blocked(cfg):
        if _local_leg_available(cfg):
            return ["local"]
        return ["cloud"]  # triggers terminal privacy_blocked
    if cfg.route_order == cloud_module.LOCAL_FIRST:
        return ["local", "cloud"] if cfg.local_model_permitted else ["cloud"]
    return ["cloud", "local"] if cfg.local_model_permitted else ["cloud"]


def _try_local_real(cfg: Settings, audio, locale: str) -> TranscriptResult:
    """Run the verified local adapter, without network access or fake fallback."""
    if not cfg.local_model_permitted:
        raise _LocalLegUnavailable("local fallback is disabled")
    info = engine_mode.device_info(cfg.model_device)
    model = None if info.gpu_required_missing else local_whisper.load_model(cfg, info.effective)
    if model is None:
        raise _LocalLegUnavailable("no verified local model for this request")
    try:
        return local_whisper.transcribe(model, audio, locale)
    except Exception as exc:
        raise _LocalLegUnavailable("local transcription failed") from exc


def _pcm_to_wav(audio) -> bytes:
    """Wrap validated PCM in a canonical WAV container for Meta cloud STT."""
    data_size = len(audio.raw_pcm)
    byte_rate = audio.sample_rate_hz * audio.channels * (audio.bits_per_sample // 8)
    block_align = audio.channels * (audio.bits_per_sample // 8)
    header = b"RIFF" + struct.pack("<I", 36 + data_size) + b"WAVEfmt "
    header += struct.pack("<IHHIIHH", 16, 1, audio.channels, audio.sample_rate_hz, byte_rate, block_align, audio.bits_per_sample)
    return header + b"data" + struct.pack("<I", data_size) + audio.raw_pcm


def _try_cloud_real(cfg: Settings, audio, request: ExecuteRequest) -> TranscriptResult:
    """Cloud leg. Raises CloudPolicyDenied (terminal) or CloudLegFailed."""
    assert cfg.cloud_url is not None and cfg.cloud_api_key is not None
    if _is_external_egress_blocked(cfg):
        # Terminal: strict-local / local-only disables the cloud path entirely.
        raise cloud_module.CloudPolicyDenied("privacy_blocked")
    if not cfg.model_id:
        raise cloud_module.CloudLegFailed("cloud model is not configured", retryable=False)
    payload = json.dumps({
        "model": cfg.model_id,
        "audioEncoding": "WAV",
        "mode": cfg.transcription_mode,
        "language": request.input.locale,
    })
    wav = _pcm_to_wav(audio)
    post_kwargs: dict[str, Any] = {
        "url": cfg.cloud_url,
        "fields": {"request": payload},
        "file_field": "audio",
        "filename": "ellai-capture.wav",
        "file_bytes": wav,
        "file_content_type": "audio/wav",
        "api_key": cfg.cloud_api_key,
        "timeout_s": cfg.cloud_timeout_ms / 1000.0,
    }
    if cfg.meta_proxy_token:
        post_kwargs["proxy_token"] = cfg.meta_proxy_token
    response = cloud_module.post_multipart(**post_kwargs)
    transcript = response.get("transcript")
    if not isinstance(transcript, str) or not transcript:
        raise cloud_module.CloudLegFailed("cloud leg returned no transcript", retryable=True)
    revision = response.get("revision", 1)
    raw_segments = response.get("segments")
    segments: list[tuple[int, int, str]] = [(0, audio.duration_ms, transcript)]
    if isinstance(raw_segments, list) and raw_segments:
        parsed: list[tuple[int, int, str]] = []
        for entry in raw_segments:
            if isinstance(entry, (list, tuple)) and len(entry) == 3 and isinstance(entry[2], str):
                parsed.append((int(entry[0]), int(entry[1]), entry[2]))
        if parsed:
            segments = parsed
    return TranscriptResult(
        transcript=transcript,
        revision=revision if isinstance(revision, int) else 1,
        is_final=True,
        locale=request.input.locale,
        duration_ms=audio.duration_ms,
        segments=segments,
    )


def _execute_real_routed(
    cfg: Settings,
    audio,
    request: ExecuteRequest,
) -> tuple[TranscriptResult, str, bool]:
    """Route across cloud/local legs with circuit breaker & epoch pinning.

    Returns ``(TranscriptResult, executed_provider, fallback_used)``.
    Exhaustion -> 503 ``model_unavailable``. Policy denial -> 503 ``privacy_blocked``.
    """
    legs = _ordered_legs(cfg)
    cloud_provider = _cloud_provider_id(cfg)
    manager = _failover()
    epoch_key = f"batch:{request.requestId}"
    try:
        for index, leg in enumerate(legs):
            is_fallback = index > 0
            try:
                if leg == "cloud":
                    if cfg.cloud_url is None:
                        continue
                    if _is_external_egress_blocked(cfg):
                        raise cloud_module.CloudPolicyDenied("privacy_blocked")
                    if not manager.allow_request(cloud_provider):
                        logger.info(
                            "Cloud provider circuit open provider=%s; checking fallback",
                            cloud_provider,
                        )
                        continue
                    result = _try_cloud_real(cfg, audio, request)
                    manager.pin_epoch(epoch_key, cloud_provider)
                    manager.record_success(cloud_provider, fallback_used=is_fallback)
                    return result, cloud_provider, is_fallback
                result = _try_local_real(cfg, audio, request.input.locale)
                manager.pin_epoch(epoch_key, LOCAL_PROVIDER_ID)
                manager.record_success(LOCAL_PROVIDER_ID, fallback_used=is_fallback)
                return result, LOCAL_PROVIDER_ID, is_fallback
            except cloud_module.CloudPolicyDenied as exc:
                raise HTTPException(
                    status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail=exc.code
                ) from exc
            except cloud_module.CloudLegFailed as exc:
                reason = f"http-{exc.status_code}" if exc.status_code is not None else "cloud_leg_failed"
                manager.record_failure(cloud_provider, reason)
                if not exc.retryable:
                    # Terminal 401/403/4xx: never silently fall back.
                    raise HTTPException(
                        status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
                        detail="model_unavailable",
                    ) from exc
                logger.info(
                    "Real leg %s failed (retryable); trying next leg outcome=%s",
                    leg,
                    reason,
                )
                continue
            except _LocalLegUnavailable as exc:
                manager.record_failure(LOCAL_PROVIDER_ID, "local_unavailable")
                logger.info("Real leg %s failed; trying next leg outcome=%s", leg, type(exc).__name__)
                continue
    finally:
        manager.release_epoch(epoch_key)
    raise HTTPException(status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable")


@app.get("/health/ready")
def ready() -> dict[str, object]:
    cfg = _settings()
    # Backend provisioning gates apply in both modes (claimed backends must
    # be provisioned); a configured cloud leg only yields the
    # missing-weights gates, never a missing-URL config error.
    if cfg.backend == "local-model" and not _model_loaded(cfg) and cfg.cloud_url is None:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable"
        )
    if cfg.backend == "remote-endpoint" and not cfg.endpoint_url and cfg.cloud_url is None:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="endpoint_unavailable",
        )
    info, status_code, code = engine_mode.rejection(cfg.fake_engine, cfg.model_device)
    if code is not None:
        raise HTTPException(status_code=status_code or 503, detail=code)
    assert info is not None
    if cfg.fake_engine:
        return {
            "status": "ready",
            "backend": cfg.backend,
            "modelLoaded": _model_loaded(cfg),
            "capabilities": advertised_capabilities(backend=cfg.backend),
            "device": info.effective,
            "deviceRequested": info.requested,
            "provisioning": cfg.provisioning,
            "modelCacheDir": cfg.model_dir,
            "transcriptionProvider": cfg.transcription_provider,
            "transcriptionMode": cfg.transcription_mode,
            "transcriptionModel": cfg.model_id,
            **_routing_status(cfg),
        }
    # Real mode: ready only if a real serving leg is configured.
    # (Readiness reports availability; per-request policy verdicts such as
    # strict-local privacy_blocked surface on execute.)
    if not (_cloud_leg_available(cfg) or _local_leg_available(cfg)):
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable"
        )
    return {
        "status": "ready",
        "backend": cfg.backend,
        "modelLoaded": _model_loaded(cfg),
        "capabilities": advertised_capabilities(backend=cfg.backend),
        "device": info.effective,
        "deviceRequested": info.requested,
        "provisioning": cfg.provisioning,
        "modelCacheDir": cfg.model_dir,
        "transcriptionProvider": cfg.transcription_provider,
        "transcriptionMode": cfg.transcription_mode,
        "transcriptionModel": cfg.model_id,
        **_routing_status(cfg),
    }


@app.get(
    "/internal/v1/providers/stats",
    dependencies=[Depends(authenticate)],
)
def provider_stats() -> dict[str, Any]:
    """Expose provider health, failure rates, circuit state, and fallback statistics."""
    return _provider_stats_snapshot(_settings())


@app.get(
    "/internal/v1/capabilities",
    response_model=CapabilityResponse,
    dependencies=[Depends(authenticate)],
)
def capabilities() -> CapabilityResponse:
    cfg = _settings()
    cloud_streaming = realtime_v2.cloud_streaming_available(cfg)
    streaming_ready = realtime_v2.local_streaming_available(cfg)
    primary_provider = (
        "cloud-muse"
        if cloud_streaming
        else ("local-whisper" if streaming_ready else "none")
    )
    return CapabilityResponse(
        worker="transcription",
        version=WORKER_VERSION,
        backend=cfg.backend,
        engine="fake-bounded" if cfg.fake_engine else "real",
        modelId=cfg.model_id,
        modelRevision=cfg.model_revision,
        modelLoaded=_model_loaded(cfg),
        capabilities=advertised_capabilities(
            backend=cfg.backend, streaming_local=streaming_ready
        )
        if cfg.fake_engine or _cloud_leg_available(cfg) or _local_leg_available(cfg)
        else [],
        privacyMode=cfg.privacy_mode,
        remoteBlocked=cfg.remote_blocked,
        supportsPartials=engine.supports_partials,
        sampleRatesHz=supported_sample_rates(),
        maxDurationMs=cfg.max_duration_ms,
        streamingLocal=StreamingLocalCapability(
            enabled=streaming_ready,
            supportsPartials=streaming_ready,
            modelReady=streaming_ready,
            cadenceMs=cfg.streaming_partial_cadence_ms,
            defaultLocale=cfg.default_locale,
        ),
        streamingRealtime=StreamingRealtimeCapability(
            enabled=cloud_streaming or streaming_ready,
            primaryProvider=primary_provider,
            fallbackAvailable=cloud_streaming and streaming_ready,
            transcriptionMode=cfg.transcription_mode,
            supportsPartials=cloud_streaming or streaming_ready,
        ),
    )


@app.post(
    "/internal/v1/execute",
    response_model=ExecuteResponse,
    dependencies=[Depends(authenticate)],
)
def execute(request: ExecuteRequest) -> ExecuteResponse:
    cfg = _settings()
    _, status_code, code = engine_mode.rejection(cfg.fake_engine, cfg.model_device)
    if code is not None:
        raise HTTPException(status_code=status_code or 503, detail=code)
    if cfg.remote_blocked:
        # Strict-local / local-only: unmasked audio must never leave the trusted boundary.
        raise HTTPException(status_code=status.HTTP_403_FORBIDDEN, detail="privacy_blocked")
    if cfg.backend == "remote-endpoint" and cfg.cloud_url is None:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="capability_unavailable",
        )
    if cfg.backend == "local-model" and not _model_loaded(cfg) and cfg.cloud_url is None:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable"
        )
    if not cfg.fake_engine and cfg.backend == "local-fake" and cfg.cloud_url is None:
        # No serving leg: the local-fake stub never serves in real mode.
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable"
        )
    if request.input.partialsRequested and not engine.supports_partials:
        # No fabricated streaming: partials only when the engine supports them.
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="capability_unavailable",
        )

    try:
        audio = validate_audio(
            audio_base64=request.input.audioBase64,
            mime_type=request.input.mimeType,
            sample_rate_hz=request.input.sampleRateHz,
            channels=request.input.channels,
            bits_per_sample=request.input.bitsPerSample,
            duration_ms=request.input.durationMs,
            max_audio_bytes=cfg.max_audio_bytes,
            max_duration_ms=cfg.max_duration_ms,
        )
    except AudioValidationError as exc:
        raise HTTPException(
            status_code=status.HTTP_400_BAD_REQUEST, detail="invalid_request"
        ) from exc

    def run_execution() -> ExecuteResponse:
        if cfg.fake_engine:
            result = engine.transcribe(audio, request.input.locale)
            executed_provider = FAKE_PROVIDER_ID
            fallback_used = False
        else:
            result, executed_provider, fallback_used = _execute_real_routed(cfg, audio, request)

        # Log metadata only: never audio bytes, transcripts, or base64 payloads.
        logger.info(
            "Transcription execute request_id=%s backend=%s provider=%s fallback=%s mime=%s rate=%d "
            "channels=%d bytes=%d duration_ms=%d locale=%s",
            request.requestId,
            cfg.backend,
            executed_provider,
            fallback_used,
            request.input.mimeType,
            audio.sample_rate_hz,
            audio.channels,
            len(audio.raw_pcm),
            audio.duration_ms,
            request.input.locale,
        )
        return ExecuteResponse(
            schemaVersion="openconnect.v1",
            requestId=request.requestId,
            backend=cfg.backend,
            modelId=cfg.model_id,
            executedProvider=executed_provider,
            fallbackUsed=fallback_used,
            transcript=result.transcript,
            revision=result.revision,
            isFinal=result.is_final,
            locale=result.locale,
            durationMs=result.duration_ms,
            segments=[TranscriptSegment(startMs=s, endMs=e, text=t) for s, e, t in result.segments],
        )

    return _execute_idempotently(request, run_execution)


def _reap_tasks(now_ms: int) -> None:
    """Transition expired claims to 'expired' so admission capacity is reclaimed and bound terminal retention."""
    max_terminal = 512
    terminal_ids: list[str] = []
    for task_id, entry in _tasks.items():
        if entry["state"] == "claimed" and entry["lease_expires_at_ms"] <= now_ms:
            entry["state"] = "expired"
            entry["expired_at_ms"] = now_ms
        if entry["state"] in ("completed", "failed", "expired"):
            terminal_ids.append(task_id)
    overflow = len(terminal_ids) - max_terminal
    if overflow > 0:
        for task_id in terminal_ids[:overflow]:
            _tasks.pop(task_id, None)


@app.post(
    "/internal/v1/tasks/claim",
    response_model=TaskClaimResponse,
    dependencies=[Depends(authenticate)],
)
def claim_task(request: TaskClaimRequest) -> TaskClaimResponse:
    cfg = _settings()
    now = _now_ms()
    _reap_tasks(now)
    live_tasks = [t for t in _tasks.values() if t["state"] == "claimed"]
    if len(live_tasks) >= cfg.max_tasks:
        raise HTTPException(status_code=status.HTTP_429_TOO_MANY_REQUESTS, detail="rate_limited")
    task_id = str(request.taskId) if request.taskId else str(uuid.uuid4())
    existing = _tasks.get(task_id)
    if existing is not None and existing["state"] == "claimed":
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="conflict")
    lease_id = str(uuid.uuid4())
    expires_at = now + request.leaseMs
    _tasks[task_id] = {
        "lease_id": lease_id,
        "lease_expires_at_ms": expires_at,
        "state": "claimed",
    }
    return TaskClaimResponse(
        taskId=uuid.UUID(task_id),
        leaseId=uuid.UUID(lease_id),
        leaseExpiresAtMs=expires_at,
        state="claimed",
    )


@app.post(
    "/internal/v1/tasks/{task_id}/heartbeat",
    response_model=TaskHeartbeatResponse,
    dependencies=[Depends(authenticate)],
)
def heartbeat_task(task_id: uuid.UUID, request: TaskHeartbeatRequest) -> TaskHeartbeatResponse:
    entry = _get_task(str(task_id))
    _require_live_lease(entry, str(request.leaseId))
    expires_at = _now_ms() + request.leaseMs
    entry["lease_expires_at_ms"] = expires_at
    return TaskHeartbeatResponse(
        taskId=task_id,
        leaseId=request.leaseId,
        leaseExpiresAtMs=expires_at,
        state="claimed",
    )


@app.post(
    "/internal/v1/tasks/{task_id}/complete",
    response_model=TaskTerminalResponse,
    dependencies=[Depends(authenticate)],
)
def complete_task(task_id: uuid.UUID, request: TaskCompleteRequest) -> TaskTerminalResponse:
    entry = _get_task(str(task_id))
    _require_live_lease(entry, str(request.leaseId))
    entry["state"] = "completed"
    entry["result_summary"] = request.resultSummary[:256]
    logger.info("Task complete task_id=%s", task_id)
    return TaskTerminalResponse(taskId=task_id, state="completed")


@app.post(
    "/internal/v1/tasks/{task_id}/fail",
    response_model=TaskTerminalResponse,
    dependencies=[Depends(authenticate)],
)
def fail_task(task_id: uuid.UUID, request: TaskFailRequest) -> TaskTerminalResponse:
    entry = _get_task(str(task_id))
    _require_live_lease(entry, str(request.leaseId))
    entry["state"] = "failed"
    entry["error"] = request.error[:256]
    logger.info("Task fail task_id=%s error=%s", task_id, request.error[:64])
    return TaskTerminalResponse(taskId=task_id, state="failed")
