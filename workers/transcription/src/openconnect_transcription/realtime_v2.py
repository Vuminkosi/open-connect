"""Persistent v2 streaming STT: Meta Muse Voice Transcribe primary, optional local Whisper fallback."""

from __future__ import annotations

import asyncio
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
import json
import logging
import uuid
from typing import Any

import websockets
from fastapi import WebSocket, WebSocketDisconnect

from openconnect_transcription import cloud, realtime_local, streaming_local
from openconnect_transcription.config import Settings
from openconnect_transcription.provider_failover import (
    LOCAL_PROVIDER_ID,
    META_PROVIDER_ID,
    ProviderFailoverManager,
)

logger = logging.getLogger("openconnect_transcription_realtime_v2")

_PARTIAL_TYPES = frozenset({"speechPartial", "transcript.partial", "partial", "transcript", "interim"})
_FINAL_TYPES = frozenset({"speechComplete", "transcript.final", "final"})


@dataclass(frozen=True)
class _UtteranceGeneration:
    """Immutable capture/epoch identity bound to one upstream provider generation."""

    generation_id: int
    capture_id: str
    speech_epoch: int
    epoch_key: str = ""
    executed_provider: str = META_PROVIDER_ID


def _is_external_egress_blocked(settings: Settings) -> bool:
    return settings.external_audio_forbidden or cloud.privacy_zone_strict()


def _is_auth_ws_error(exc: BaseException) -> bool:
    """Detect terminal 401/403 handshake rejections that must never trigger retry/fallback."""
    status_code = getattr(exc, "status_code", None)
    if status_code is None:
        response = getattr(exc, "response", None)
        status_code = getattr(response, "status_code", None)
    return status_code in (401, 403)


async def _open_muse_upstream(settings: Settings) -> tuple[Any, Any]:
    """Open and handshake a fresh Meta Muse Voice Transcribe realtime WebSocket session."""
    if _is_external_egress_blocked(settings):
        raise cloud.CloudPolicyDenied("privacy_blocked")
    assert settings.cloud_api_key is not None and settings.model_id is not None
    handshake = json.dumps(
        {
            "authorization": {"accessToken": f"Bearer {settings.cloud_api_key}"},
            "audioEncoding": "PCM_24KHZ",
            "model": settings.model_id,
            "mode": settings.transcription_mode,
        }
    )
    connect_kwargs: dict[str, Any] = {"open_timeout": 10}
    if settings.meta_proxy_token:
        if settings.transcription_realtime_url != "wss://api.meta.ai/v1/asr/realtime":
            raise ValueError("invalid Meta realtime egress destination")
        connect_kwargs["proxy"] = cloud.meta_proxy_url(settings.meta_proxy_token)
    else:
        connect_kwargs["proxy"] = None
    upstream_cm = websockets.connect(settings.transcription_realtime_url, **connect_kwargs)
    upstream = await upstream_cm.__aenter__()
    try:
        await upstream.send(handshake)
        acknowledgement = json.loads(await asyncio.wait_for(upstream.recv(), timeout=10))
        if not isinstance(acknowledgement, dict) or not acknowledgement.get("sessionId"):
            raise ValueError("Meta realtime handshake rejected")
    except Exception:
        try:
            await upstream_cm.__aexit__(None, None, None)
        except Exception:
            pass
        raise
    return upstream_cm, upstream


async def _open_muse_upstream_with_retry(
    settings: Settings,
    *,
    opener: Callable[[], Awaitable[tuple[Any, Any]]] | None = None,
    failover: ProviderFailoverManager | None = None,
    sleep_fn: Callable[[float], Awaitable[None]] = asyncio.sleep,
) -> tuple[Any, Any]:
    """Open a Meta realtime WebSocket with bounded exponential-backoff reconnection."""
    if _is_external_egress_blocked(settings):
        raise cloud.CloudPolicyDenied("privacy_blocked")
    provider_id = settings.transcription_provider or META_PROVIDER_ID
    if failover is not None and not failover.allow_request(provider_id):
        raise ConnectionError(f"circuit_open:{provider_id}")

    open_fn = opener if opener is not None else (lambda: _open_muse_upstream(settings))
    max_attempts = max(1, settings.realtime_reconnect_max_attempts + 1)
    base_backoff_s = settings.realtime_reconnect_backoff_ms / 1000.0
    last_exc: Exception | None = None

    for attempt in range(max_attempts):
        try:
            cm, sock = await open_fn()
            if failover is not None:
                failover.record_success(provider_id)
            return cm, sock
        except cloud.CloudPolicyDenied:
            raise
        except Exception as exc:
            last_exc = exc
            if _is_auth_ws_error(exc):
                if failover is not None:
                    failover.record_failure(provider_id, "ws-auth-rejected")
                raise
            if failover is not None:
                failover.record_failure(provider_id, type(exc).__name__)
            if attempt + 1 >= max_attempts:
                break
            backoff_s = min(base_backoff_s * (2**attempt), 5.0)
            logger.info(
                "Meta realtime reconnect attempt=%d/%d outcome=%s backoff_s=%.3f",
                attempt + 1,
                max_attempts - 1,
                type(exc).__name__,
                backoff_s,
            )
            await sleep_fn(backoff_s)
    assert last_exc is not None
    raise last_exc


def cloud_streaming_available(settings: Settings) -> bool:
    """Return True when Meta Muse realtime is configured and permitted by privacy policy."""
    return (
        settings.cloud_url is not None
        and settings.cloud_api_key is not None
        and settings.model_id is not None
        and settings.model_id != ""
        and not _is_external_egress_blocked(settings)
    )


def local_streaming_available(settings: Settings) -> bool:
    """Return True when verified local Whisper streaming is explicitly permitted and ready."""
    if not settings.local_model_permitted:
        return False
    return realtime_local.load_local_model(settings) is not None


async def transcribe_v2(
    websocket: WebSocket,
    settings: Settings,
    *,
    failover: ProviderFailoverManager | None = None,
) -> None:
    """Serve persistent v2 streaming STT: Meta Muse primary, optional local Whisper fallback."""
    await websocket.accept()
    provider_id = settings.transcription_provider or META_PROVIDER_ID

    if _is_external_egress_blocked(settings):
        # Privacy fail-closed: NEVER attempt external Meta WebSocket egress.
        if local_streaming_available(settings):
            if failover is not None:
                failover.record_success(LOCAL_PROVIDER_ID, fallback_used=False)
            await streaming_local.transcribe_stream(websocket, settings, accept=False)
            return
        await websocket.close(code=1008, reason="privacy_blocked")
        return

    if not cloud_streaming_available(settings):
        await streaming_local.transcribe_stream(websocket, settings, accept=False)
        return

    try:
        upstream_cm, upstream = await _open_muse_upstream_with_retry(
            settings,
            failover=failover,
        )
    except cloud.CloudPolicyDenied:
        await websocket.close(code=1008, reason="privacy_blocked")
        return
    except Exception as exc:
        logger.info(
            "Meta Muse connect/handshake failed provider=%s outcome=%s; checking local fallback",
            provider_id,
            type(exc).__name__,
        )
        if not _is_auth_ws_error(exc) and local_streaming_available(settings):
            if failover is not None:
                failover.record_success(LOCAL_PROVIDER_ID, fallback_used=True)
            await streaming_local.transcribe_stream(websocket, settings, accept=False)
            return
        await websocket.close(code=1013, reason="provider_unavailable")
        return

    try:
        await _bridge_muse_session(websocket, upstream, settings, failover=failover)
    finally:
        try:
            await upstream_cm.__aexit__(None, None, None)
        except Exception:
            pass


async def _bridge_muse_session(
    websocket: WebSocket,
    upstream: Any,
    settings: Settings,
    *,
    open_upstream: Callable[[], Awaitable[tuple[Any, Any]]] | None = None,
    failover: ProviderFailoverManager | None = None,
    sleep_fn: Callable[[float], Awaitable[None]] = asyncio.sleep,
) -> None:
    """Bridge persistent multi-utterance v2 control/PCM messages with Meta Muse.

    Each utterance generation is bound to an immutable ``_UtteranceGeneration`` and an
    isolated upstream provider session so late events from a canceled or superseded
    utterance can never be relabeled onto a newer capture or speech epoch.
    Continuous listening during assistant playback is preserved across utterances.
    """
    provider_id = settings.transcription_provider or META_PROVIDER_ID
    session_id = uuid.uuid4().hex[:12]

    async def _default_opener() -> tuple[Any, Any]:
        return await _open_muse_upstream_with_retry(
            settings,
            failover=failover,
            sleep_fn=sleep_fn,
        )

    upstream_opener = open_upstream if open_upstream is not None else _default_opener
    send_lock = asyncio.Lock()

    next_generation_id = 0
    active_generation: _UtteranceGeneration | None = None
    active_upstream: Any | None = None
    active_upstream_cm: Any | None = None
    active_reader: asyncio.Task[None] | None = None
    virgin_upstream: Any | None = upstream
    utterance_bytes = 0
    cancelled_generations: set[int] = set()
    finalized_generations: set[int] = set()
    ended_input_generations: set[int] = set()
    provider_failure: BaseException | None = None
    provider_failed_event = asyncio.Event()

    duration_limit = min(settings.max_duration_ms, streaming_local.MAX_UTTERANCE_MS)
    utterance_limit = min(
        settings.max_audio_bytes,
        streaming_local.MAX_UTTERANCE_BYTES,
        duration_limit * streaming_local.BYTES_PER_SECOND // 1000,
    )
    if utterance_limit < streaming_local.MIN_AUDIO_BYTES:
        utterance_limit = streaming_local.MAX_UTTERANCE_BYTES

    await websocket.send_json(
        {
            "type": "sessionReady",
            "version": 2,
            "provider": "cloud-muse",
            "executedProvider": provider_id,
            "fallbackUsed": False,
            "model": settings.model_id,
            "mode": settings.transcription_mode,
            "supportsPartials": True,
            "sampleRateHz": streaming_local.SAMPLE_RATE_HZ,
            "channels": streaming_local.CHANNELS,
        }
    )

    async def _send_client(payload: dict[str, Any]) -> None:
        async with send_lock:
            await websocket.send_json(payload)

    async def _close_upstream(sock: Any | None, cm: Any | None) -> None:
        if cm is not None:
            try:
                await cm.__aexit__(None, None, None)
            except Exception:
                pass
            return
        if sock is not None:
            try:
                await sock.close()
            except Exception:
                pass

    def _release_generation_pin(gen: _UtteranceGeneration | None) -> None:
        if failover is not None and gen is not None and gen.epoch_key:
            failover.release_epoch(gen.epoch_key)

    async def _teardown_active(*, mark_cancelled: bool) -> None:
        nonlocal active_generation, active_upstream, active_upstream_cm, active_reader, utterance_bytes
        gen = active_generation
        sock = active_upstream
        cm = active_upstream_cm
        reader = active_reader

        if gen is not None and mark_cancelled:
            cancelled_generations.add(gen.generation_id)
        if gen is not None:
            ended_input_generations.discard(gen.generation_id)
        _release_generation_pin(gen)

        active_generation = None
        active_upstream = None
        active_upstream_cm = None
        active_reader = None
        utterance_bytes = 0

        if reader is not None:
            reader.cancel()
            try:
                await reader
            except asyncio.CancelledError:
                pass
            except Exception:
                pass

        await _close_upstream(sock, cm)

    async def _provider_to_client(gen: _UtteranceGeneration, sock: Any) -> None:
        nonlocal provider_failure
        reconciler = streaming_local.TranscriptReconciler()
        try:
            async for raw_msg in sock:
                if (
                    active_generation is not gen
                    or gen.generation_id in cancelled_generations
                    or gen.generation_id in finalized_generations
                ):
                    return
                if isinstance(raw_msg, bytes):
                    continue
                try:
                    event = json.loads(raw_msg)
                except (ValueError, TypeError):
                    continue
                if not isinstance(event, dict):
                    continue

                evt_type = str(event.get("type") or "")
                raw_transcript = event.get("text")
                if not isinstance(raw_transcript, str):
                    raw_transcript = event.get("transcript")
                if not isinstance(raw_transcript, str):
                    continue

                if (
                    active_generation is not gen
                    or gen.generation_id in cancelled_generations
                    or gen.generation_id in finalized_generations
                ):
                    return

                is_final = evt_type in _FINAL_TYPES or event.get("isFinal") is True or event.get("final") is True
                if is_final:
                    finalized_generations.add(gen.generation_id)
                    _release_generation_pin(gen)
                    final = reconciler.finalize(raw_transcript)
                    await _send_client(
                        {
                            "type": "transcript.final",
                            "captureId": gen.capture_id,
                            "speechEpoch": gen.speech_epoch,
                            "revision": final.revision,
                            "text": final.text,
                            "isEmpty": final.is_empty,
                            "authoritative": True,
                            "executedProvider": gen.executed_provider,
                            "fallbackUsed": False,
                        }
                    )
                    reconciler.reset()
                    return
                if evt_type in _PARTIAL_TYPES or not is_final:
                    hyp = reconciler.reconcile_partial(raw_transcript)
                    if hyp is not None:
                        await _send_client(
                            {
                                "type": "transcript.partial",
                                "captureId": gen.capture_id,
                                "speechEpoch": gen.speech_epoch,
                                "revision": hyp.revision,
                                "text": hyp.text,
                                "stableText": hyp.stable_text,
                                "unstableText": hyp.unstable_text,
                                "authoritative": False,
                                "executedProvider": gen.executed_provider,
                            }
                        )
            if (active_generation is gen and gen.generation_id not in cancelled_generations
                    and gen.generation_id not in finalized_generations):
                raise ConnectionError("provider_closed_before_final")
        except asyncio.CancelledError:
            return
        except Exception as exc:
            if (
                active_generation is gen
                and gen.generation_id not in cancelled_generations
                and gen.generation_id not in finalized_generations
            ):
                if failover is not None:
                    failover.record_failure(gen.executed_provider, type(exc).__name__)
                provider_failure = exc
                provider_failed_event.set()

    async def _start_generation(cid: str, epoch: int) -> None:
        nonlocal next_generation_id, active_generation, active_upstream, active_upstream_cm
        nonlocal active_reader, virgin_upstream, utterance_bytes

        reusable_sock: Any | None = None
        reusable_cm: Any | None = None
        if active_generation is not None:
            if (
                active_generation.generation_id in finalized_generations
                and active_generation.generation_id not in ended_input_generations
                and active_generation.generation_id not in cancelled_generations
                and active_upstream is not None
            ):
                # Previous utterance already emitted its final cleanly on this persistent
                # ENDPOINTING socket; stop its completed reader and reuse the socket for
                # a fresh immutable generation.
                prev_reader = active_reader
                reusable_sock = active_upstream
                reusable_cm = active_upstream_cm
                active_generation = None
                active_upstream = None
                active_upstream_cm = None
                active_reader = None
                utterance_bytes = 0
                if prev_reader is not None:
                    prev_reader.cancel()
                    try:
                        await prev_reader
                    except asyncio.CancelledError:
                        pass
                    except Exception:
                        pass
            else:
                await _teardown_active(
                    mark_cancelled=active_generation.generation_id not in finalized_generations
                )

        if reusable_sock is not None:
            sock = reusable_sock
            cm = reusable_cm
        elif virgin_upstream is not None:
            sock = virgin_upstream
            cm = None
            virgin_upstream = None
        else:
            cm, sock = await upstream_opener()

        next_generation_id += 1
        epoch_key = f"{session_id}:{cid}:{epoch}"
        pinned_provider = (
            failover.pin_epoch(epoch_key, provider_id) if failover is not None else provider_id
        )
        gen = _UtteranceGeneration(
            generation_id=next_generation_id,
            capture_id=cid,
            speech_epoch=epoch,
            epoch_key=epoch_key,
            executed_provider=pinned_provider,
        )
        active_generation = gen
        active_upstream = sock
        active_upstream_cm = cm
        utterance_bytes = 0
        active_reader = asyncio.create_task(_provider_to_client(gen, sock))

    async def client_to_provider() -> None:
        nonlocal utterance_bytes
        while True:
            if provider_failed_event.is_set() and provider_failure is not None:
                raise provider_failure

            recv_task = asyncio.create_task(websocket.receive())
            fail_task = asyncio.create_task(provider_failed_event.wait())
            done, pending = await asyncio.wait(
                {recv_task, fail_task},
                return_when=asyncio.FIRST_COMPLETED,
            )
            for pending_task in pending:
                pending_task.cancel()
                try:
                    await pending_task
                except asyncio.CancelledError:
                    pass

            if fail_task in done and provider_failure is not None:
                raise provider_failure

            message = recv_task.result()
            if message.get("type") == "websocket.disconnect":
                await _teardown_active(mark_cancelled=True)
                return

            payload = message.get("bytes")
            if payload is not None:
                if active_generation is not None and active_generation.generation_id in ended_input_generations:
                    # The provider stream is half-closed; wait for a new capture epoch.
                    continue
                if (
                    active_generation is None
                    or active_generation.generation_id in finalized_generations
                ):
                    await _start_generation(f"cap-{uuid.uuid4().hex[:12]}", 0)
                if (
                    not payload
                    or len(payload) % 2 != 0
                    or len(payload) > streaming_local.MAX_FRAME_BYTES
                    or utterance_bytes + len(payload) > utterance_limit
                ):
                    raise ValueError("invalid_pcm_stream")
                utterance_bytes += len(payload)
                assert active_upstream is not None
                await active_upstream.send(payload)
                continue

            raw_text = message.get("text")
            if raw_text is None:
                continue
            try:
                control = json.loads(raw_text)
            except (ValueError, TypeError):
                raise ValueError("invalid_control") from None

            if not isinstance(control, dict) or not isinstance(control.get("type"), str):
                raise ValueError("invalid_control")

            msg_type = control["type"]
            if msg_type == "startUtterance":
                cid = streaming_local._parse_capture_id(control.get("captureId"), required=True)
                epoch = streaming_local._parse_speech_epoch(control.get("speechEpoch"), default=0)
                if not cid or epoch is None:
                    raise ValueError("invalid_control")
                await _start_generation(cid, epoch)
                continue

            if msg_type == "cancelUtterance":
                await _teardown_active(mark_cancelled=True)
                continue

            if msg_type == "endUtterance":
                req_cid = streaming_local._parse_capture_id(
                    control.get("captureId"), required=False
                )
                req_epoch = streaming_local._parse_speech_epoch(
                    control.get("speechEpoch"), default=None
                )
                if req_cid == "" or ("speechEpoch" in control and req_epoch is None):
                    raise ValueError("invalid_control")
                if active_generation is None or active_upstream is None:
                    continue
                if req_cid is not None and req_cid != active_generation.capture_id:
                    continue
                if req_epoch is not None and req_epoch != active_generation.speech_epoch:
                    continue
                if active_generation.generation_id not in ended_input_generations:
                    ended_input_generations.add(active_generation.generation_id)
                    await active_upstream.send(json.dumps({"type": "endStream"}))
                continue

            if msg_type == "closeSession":
                await _teardown_active(mark_cancelled=True)
                await websocket.close(code=1000)
                return

            raise ValueError("invalid_control")

    try:
        await client_to_provider()
    except WebSocketDisconnect:
        return
    except ValueError as exc:
        await websocket.close(code=1003, reason=str(exc))
    except Exception as exc:
        logger.info("Realtime v2 Muse session failed outcome=%s", type(exc).__name__)
        try:
            await websocket.close(code=1013, reason="provider_unavailable")
        except Exception:
            pass
    finally:
        await _teardown_active(mark_cancelled=True)
        if virgin_upstream is not None:
            await _close_upstream(virgin_upstream, None)
            virgin_upstream = None
