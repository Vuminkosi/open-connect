"""Transcription boundary for inspecting generated audio (cloud-first with local fallback)."""

from __future__ import annotations

import base64
import hashlib
import json
from collections.abc import Callable
from typing import Any

from fastapi import APIRouter, Depends, HTTPException, Request
from fastapi.responses import JSONResponse
from pydantic import ValidationError
from starlette.concurrency import run_in_threadpool

from openconnect_transcription import cloud as cloud_module
from openconnect_transcription import engine_mode
from openconnect_transcription.config import Settings
from openconnect_transcription.engine import TranscriptResult, local_whisper, supported_sample_rates
from openconnect_transcription.engine.audio import AudioValidationError, ValidatedAudio, validate_audio
from openconnect_transcription.provider_failover import LOCAL_PROVIDER_ID, META_PROVIDER_ID, ProviderFailoverManager
from openconnect_transcription.schemas import ExecuteRequest


def cloud_model_fingerprint(
    provider: str,
    model_id: str,
    model_revision: str,
    cloud_url: str,
) -> str:
    """Compute a deterministic 64-hex SHA-256 identity fingerprint for a cloud transcription model."""
    payload = json.dumps(
        {
            "modelId": model_id,
            "modelRevision": model_revision,
            "provider": provider,
            "url": cloud_url,
        },
        separators=(",", ":"),
        sort_keys=True,
    ).encode("utf-8")
    return hashlib.sha256(payload).hexdigest()


def create_audio_inspection_router(
    settings: Callable[[], Settings],
    authenticate: Callable,
    cloud_transcribe: Callable[[Settings, ValidatedAudio, ExecuteRequest], TranscriptResult] | None = None,
    failover: Callable[[], ProviderFailoverManager] | None = None,
) -> APIRouter:
    router = APIRouter()

    def _external_blocked(cfg: Settings) -> bool:
        return cfg.external_audio_forbidden or cloud_module.privacy_zone_strict()

    def _cloud_identity(cfg: Settings) -> tuple[str, str, str] | None:
        if (
            cloud_transcribe is None
            or cfg.cloud_url is None
            or not cfg.cloud_api_key
            or not cfg.model_id
            or not cfg.model_revision
            or _external_blocked(cfg)
        ):
            return None
        provider = cfg.transcription_provider or META_PROVIDER_ID
        fingerprint = cloud_model_fingerprint(provider, cfg.model_id, cfg.model_revision, cfg.cloud_url)
        return cfg.model_id, cfg.model_revision, fingerprint

    def _local_verified(cfg: Settings) -> tuple[Any, str, str, str] | None:
        if not cfg.local_model_permitted:
            return None
        info, _status, code = engine_mode.rejection(False, cfg.model_device)
        if code is not None or info is None:
            return None
        loaded = local_whisper.load_verified_model(cfg, info.effective)
        if loaded is None:
            return None
        model, fingerprint = loaded
        local_model_id = cfg.local_model_id or cfg.model_id
        local_model_revision = cfg.local_model_revision or cfg.model_revision
        if not local_model_id or not local_model_revision:
            return None
        return model, fingerprint, local_model_id, local_model_revision

    def _ordered_legs(cfg: Settings) -> list[str]:
        if cfg.cloud_url is None:
            return ["local"]
        if _external_blocked(cfg):
            return ["local"] if cfg.local_model_permitted else ["cloud"]
        if cfg.route_order == cloud_module.LOCAL_FIRST:
            return ["local", "cloud"] if cfg.local_model_permitted else ["cloud"]
        return ["cloud", "local"] if cfg.local_model_permitted else ["cloud"]

    @router.get("/internal/v1/audio-inspection/ready", dependencies=[Depends(authenticate)])
    def ready() -> JSONResponse:
        cfg = settings()
        if cfg.fake_engine:
            raise HTTPException(status_code=503, detail="capability_unavailable")
        for leg in _ordered_legs(cfg):
            if leg == "cloud":
                cloud_id = _cloud_identity(cfg)
                if cloud_id is not None:
                    model_id, model_revision, fingerprint = cloud_id
                    return JSONResponse(
                        {
                            "ready": True,
                            "modelId": model_id,
                            "modelRevision": model_revision,
                            "modelFingerprint": fingerprint,
                            "maxAudioBytes": cfg.max_audio_bytes,
                            "maxDurationMs": cfg.max_duration_ms,
                            "sampleRatesHz": supported_sample_rates(),
                        },
                        headers={"Cache-Control": "no-store"},
                    )
            else:
                local = _local_verified(cfg)
                if local is not None:
                    _, fingerprint, model_id, model_revision = local
                    return JSONResponse(
                        {
                            "ready": True,
                            "modelId": model_id,
                            "modelRevision": model_revision,
                            "modelFingerprint": fingerprint,
                            "maxAudioBytes": cfg.max_audio_bytes,
                            "maxDurationMs": cfg.max_duration_ms,
                            "sampleRatesHz": supported_sample_rates(),
                        },
                        headers={"Cache-Control": "no-store"},
                    )
        raise HTTPException(status_code=503, detail="model_unavailable")

    @router.post("/internal/v1/audio-inspection/transcribe", dependencies=[Depends(authenticate)])
    async def inspect(http: Request) -> JSONResponse:
        if http.headers.get("content-type", "").split(";", 1)[0].strip().lower() != "application/json" or "content-encoding" in http.headers:
            raise HTTPException(status_code=415, detail="invalid_request")
        limit = 8_002_048
        length = http.headers.get("content-length")
        if length is not None and (not length.isascii() or not length.isdigit() or int(length) > limit):
            raise HTTPException(status_code=413, detail="invalid_request")
        body = bytearray()
        try:
            async for chunk in http.stream():
                if len(body) + len(chunk) > limit:
                    raise HTTPException(status_code=413, detail="invalid_request")
                body.extend(chunk)

            def unique(pairs):
                result = {}
                for key, value in pairs:
                    if key in result:
                        raise ValueError("duplicate JSON property")
                    result[key] = value
                return result

            try:
                value = json.loads(body, object_pairs_hook=unique)
                request = ExecuteRequest.model_validate(value)
            except (ValueError, ValidationError, UnicodeDecodeError) as exc:
                raise HTTPException(status_code=400, detail="invalid_request") from exc
            result = await run_in_threadpool(transcribe, request)
            return JSONResponse(result, headers={"Cache-Control": "no-store"})
        finally:
            body[:] = b"\x00" * len(body)

    def transcribe(request: ExecuteRequest) -> dict[str, object]:
        if request.idempotencyKey is not None or request.input.partialsRequested:
            raise HTTPException(status_code=503, detail="capability_unavailable")
        cfg = settings()
        if cfg.fake_engine:
            raise HTTPException(status_code=503, detail="capability_unavailable")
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
            raise HTTPException(status_code=400, detail="invalid_request") from exc

        legs = _ordered_legs(cfg)
        manager = failover() if failover is not None else None
        cloud_provider = cfg.transcription_provider or META_PROVIDER_ID
        encoded = base64.b64decode(request.input.audioBase64, validate=True)
        audio_sha256 = hashlib.sha256(encoded).hexdigest()

        for index, leg in enumerate(legs):
            is_fallback = index > 0
            if leg == "cloud":
                if cfg.cloud_url is None or cloud_transcribe is None:
                    continue
                if _external_blocked(cfg):
                    raise HTTPException(status_code=503, detail="privacy_blocked")
                cloud_id = _cloud_identity(cfg)
                if cloud_id is None:
                    continue
                if manager is not None and not manager.allow_request(cloud_provider):
                    continue
                try:
                    result = cloud_transcribe(cfg, audio, request)
                except cloud_module.CloudPolicyDenied as exc:
                    raise HTTPException(status_code=503, detail=exc.code) from exc
                except cloud_module.CloudLegFailed as exc:
                    reason = f"http-{exc.status_code}" if exc.status_code is not None else "cloud_leg_failed"
                    if manager is not None:
                        manager.record_failure(cloud_provider, reason)
                    if not exc.retryable:
                        raise HTTPException(status_code=503, detail="model_unavailable") from exc
                    continue
                if manager is not None:
                    manager.record_success(cloud_provider, fallback_used=is_fallback)
                model_id, model_revision, fingerprint = cloud_id
                return {
                    "schemaVersion": "openconnect.audio-inspection.transcript/v1",
                    "requestId": str(request.requestId),
                    "modelId": model_id,
                    "modelRevision": model_revision,
                    "modelFingerprint": fingerprint,
                    "audioSha256": audio_sha256,
                    "transcript": result.transcript,
                    "locale": result.locale,
                    "durationMs": result.duration_ms,
                }
            else:
                local = _local_verified(cfg)
                if local is None:
                    if manager is not None:
                        manager.record_failure(LOCAL_PROVIDER_ID, "local_unavailable")
                    continue
                model, fingerprint, model_id, model_revision = local
                try:
                    result = local_whisper.transcribe(model, audio, request.input.locale)
                except Exception:
                    if manager is not None:
                        manager.record_failure(LOCAL_PROVIDER_ID, "local_unavailable")
                    continue
                if manager is not None:
                    manager.record_success(LOCAL_PROVIDER_ID, fallback_used=is_fallback)
                return {
                    "schemaVersion": "openconnect.audio-inspection.transcript/v1",
                    "requestId": str(request.requestId),
                    "modelId": model_id,
                    "modelRevision": model_revision,
                    "modelFingerprint": fingerprint,
                    "audioSha256": audio_sha256,
                    "transcript": result.transcript,
                    "locale": result.locale,
                    "durationMs": result.duration_ms,
                }

        raise HTTPException(status_code=503, detail="model_unavailable")

    return router
