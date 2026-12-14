"""Opt-in Cloud inference route with private worker authentication."""
from __future__ import annotations

import asyncio
import hmac
import os
import threading
from functools import lru_cache
from pathlib import Path

from fastapi import APIRouter, Request
from fastapi.responses import JSONResponse
from starlette.concurrency import run_in_threadpool

from openconnect_inference.cloud_consumption import CloudConsumptionClient
from openconnect_inference.cloud_execution import active_executions, execute_claimed

router = APIRouter()


def cloud_enabled() -> bool:
    return os.environ.get("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "false").lower() == "true"


def cloud_mode_blocks_legacy() -> bool:
    return os.environ.get("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "false").lower() != "false"


@lru_cache(maxsize=1)
def configured_client() -> CloudConsumptionClient | None:
    if not cloud_enabled():
        return None
    names = ("OPENCONNECT_CLOUD_AUTHORITY_ORIGIN", "OPENCONNECT_CLOUD_AUTHORITY_CA_FILE",
             "OPENCONNECT_CLOUD_WORKER_CERT_FILE", "OPENCONNECT_CLOUD_WORKER_KEY_FILE")
    values = [os.environ.get(name) for name in names]
    if not all(values):
        return None
    origin, ca, cert, key = values
    assert origin is not None and ca is not None and cert is not None and key is not None
    try:
        return CloudConsumptionClient(origin, Path(ca), Path(cert), Path(key))
    except (ValueError, OSError):
        return None


def _authorized(request: Request) -> bool:
    token = os.environ.get("OPENCONNECT_WORKER_TOKEN", "")
    token_file = os.environ.get("OPENCONNECT_WORKER_TOKEN_FILE", "")
    if token_file:
        if token or not Path(token_file).is_absolute():
            return False
        try:
            with Path(token_file).open("rb") as source:
                raw = source.read(515)
            if raw.endswith(b"\r\n"):
                raw = raw[:-2]
            elif raw.endswith(b"\n"):
                raw = raw[:-1]
            if not 1 <= len(raw) <= 512 or any(byte < 33 or byte > 126 for byte in raw):
                return False
            token = raw.decode("ascii")
        except (OSError, ValueError):
            return False
    values = request.headers.getlist("authorization")
    if not token or len(values) != 1 or not values[0].startswith("Bearer "):
        return False
    try:
        return hmac.compare_digest(
            values[0].removeprefix("Bearer ").encode("utf-8", "surrogatepass"),
            token.encode("utf-8", "surrogatepass"),
        )
    except TypeError:
        return False


def _unavailable() -> JSONResponse:
    return JSONResponse(status_code=503, content={"status": "unavailable"}, headers={"Cache-Control": "no-store"})


def _runtime_provider_stats(runtime: object) -> dict[str, object] | None:
    stats_fn = getattr(runtime, "provider_stats", None)
    if callable(stats_fn):
        return stats_fn()
    return None


@router.get("/internal/cloud/v1/inference/ready")
async def ready(request: Request) -> JSONResponse:
    if not _authorized(request):
        return JSONResponse(status_code=401, content={"status": "unauthorized"})
    runtime = getattr(request.app.state, "cloud_inference_runtime", None)
    client = configured_client()
    if (
        not cloud_enabled()
        or runtime is None
        or client is None
        or not getattr(runtime, "model_id", None)
        or not getattr(runtime, "model_revision", None)
        or not getattr(runtime, "model_digest", None)
    ):
        return _unavailable()
    deployment = await run_in_threadpool(client.ready_deployment)
    if deployment is None:
        return _unavailable()
    ready_fn = getattr(runtime, "ready", None)
    if callable(ready_fn) and not await run_in_threadpool(ready_fn):
        return _unavailable()
    payload: dict[str, object] = {
        "status": "ready",
        "deploymentId": deployment,
        "modelId": runtime.model_id,
        "modelRevision": runtime.model_revision,
        "modelDigest": runtime.model_digest,
        "operations": ["chat"],
        "activeExecutions": active_executions(),
        "maxConcurrency": 1,
    }
    stats = _runtime_provider_stats(runtime)
    if stats is not None:
        payload["providers"] = stats
    return JSONResponse(
        payload,
        headers={"Cache-Control": "no-store"},
    )


@router.get("/internal/cloud/v1/inference/providers/stats")
async def provider_stats(request: Request) -> JSONResponse:
    if not _authorized(request):
        return JSONResponse(status_code=401, content={"status": "unauthorized"})
    runtime = getattr(request.app.state, "cloud_inference_runtime", None)
    if not cloud_enabled() or runtime is None:
        return _unavailable()
    stats = _runtime_provider_stats(runtime)
    if stats is None:
        provider_name = getattr(runtime, "provider_name", "local-gguf")
        stats = {
            "primaryProvider": provider_name,
            "fallbackEnabled": False,
            "fallbackProviders": [],
            "fallbackActivations": 0,
            "fallbackSuccesses": 0,
            "fallbackFailures": 0,
            "terminalDenials": 0,
            "providers": {
                provider_name: {
                    "name": provider_name,
                    "circuitState": "closed",
                    "healthy": True,
                    "failureRate": 0.0,
                    "consecutiveFailures": 0,
                    "totalRequests": 0,
                    "totalSuccesses": 0,
                    "totalFailures": 0,
                    "lastError": None,
                }
            },
        }
    return JSONResponse(stats, headers={"Cache-Control": "no-store"})


@router.post("/internal/cloud/v1/inference/execute")
async def execute(request: Request) -> JSONResponse:
    if not _authorized(request):
        return JSONResponse(status_code=401, content={"status": "unauthorized"})
    if request.headers.get("content-type", "").lower() != "application/json" or "content-encoding" in request.headers:
        return JSONResponse(status_code=415, content={"status": "invalid_request"})
    runtime = getattr(request.app.state, "cloud_inference_runtime", None)
    client = configured_client()
    if not cloud_enabled() or runtime is None or client is None:
        return _unavailable()
    body = bytearray()
    cancel_event = threading.Event()
    try:
        async for chunk in request.stream():
            if len(body) + len(chunk) > 180000:
                return JSONResponse(status_code=413, content={"status": "invalid_request"})
            body.extend(chunk)
        exec_task = asyncio.create_task(
            asyncio.to_thread(execute_claimed, bytes(body), runtime, client, cancel_event=cancel_event)
        )

        async def _watch_disconnect() -> None:
            while not exec_task.done():
                if await request.is_disconnected():
                    cancel_event.set()
                    return
                await asyncio.sleep(0.05)

        watcher = asyncio.create_task(_watch_disconnect())
        try:
            result = await exec_task
        except asyncio.CancelledError:
            cancel_event.set()
            raise
        finally:
            watcher.cancel()
            try:
                await watcher
            except asyncio.CancelledError:
                pass
        if result is None:
            return _unavailable()
        response_headers = {"Cache-Control": "no-store"}
        executed_provider = result.get("executedProvider")
        fallback_used = result.get("fallbackUsed")
        if isinstance(executed_provider, str):
            response_headers["X-OpenConnect-Executed-Provider"] = executed_provider
        if isinstance(fallback_used, bool):
            response_headers["X-OpenConnect-Fallback-Used"] = "true" if fallback_used else "false"

        response_modes = request.headers.getlist("x-openconnect-inference-response")
        if response_modes == ["finish-reason-v1"]:
            # Strict finish-reason-v1 dispatchers allow only schemaVersion, requestId,
            # modelId, output, usage, and finishReason in the JSON body.
            result.pop("executedProvider", None)
            result.pop("fallbackUsed", None)
            result.pop("toolCalls", None)
        elif response_modes == ["tool-calls-v1"]:
            # Provider metadata travels in headers; tool calls remain in the
            # screened result for gateways that explicitly negotiated them.
            result.pop("executedProvider", None)
            result.pop("fallbackUsed", None)
        elif response_modes != ["provider-meta-v1"]:
            result.pop("finishReason", None)
        return JSONResponse(result, headers=response_headers)
    except Exception:
        cancel_event.set()
        return _unavailable()
    finally:
        body[:] = b"\0" * len(body)
