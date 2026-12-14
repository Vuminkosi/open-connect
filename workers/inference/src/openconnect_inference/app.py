"""Private HTTP API for the self-hosted inference worker."""

from __future__ import annotations

import hashlib
import hmac
import logging
import time
import uuid
from contextlib import asynccontextmanager
from typing import Annotated, Any, Callable

from fastapi import Depends, FastAPI, Header, HTTPException, status
from openconnect_worker_common.idempotency import (
    IDEMPOTENCY_CONFLICT,
    IdempotencyCache,
    IdempotencyConflict,
    IdempotencyPendingTimeout,
    request_fingerprint,
)

from openconnect_inference.config import (
    CONTRIBUTOR_CODE,
    Settings,
    contributor_approved,
    contributor_gate_blocks,
)
from openconnect_inference import cloud as cloud_module
from openconnect_inference import engine_mode
from openconnect_inference.engine import FakeInferenceEngine, advertised_capabilities
from openconnect_inference.cloud_api import cloud_mode_blocks_legacy, router as cloud_inference_router
from openconnect_inference.extraction_api import ready as extraction_ready, router as extraction_router
from openconnect_inference.schemas import (
    CapabilityResponse,
    ExecuteRequest,
    ExecuteResponse,
    StreamChunk,
    TaskClaimRequest,
    TaskClaimResponse,
    TaskCompleteRequest,
    TaskFailRequest,
    TaskHeartbeatRequest,
    TaskHeartbeatResponse,
    TaskTerminalResponse,
    Usage,
)

logger = logging.getLogger("openconnect_inference")
@asynccontextmanager
async def lifespan(app: FastAPI):
    """Load optional verified extraction assets without provisioning on request paths."""
    from fastapi.concurrency import run_in_threadpool
    from openconnect_inference.cloud_runtime import load_cloud_runtime
    from openconnect_inference.extraction_runtime import load_runtime

    app.state.cloud_inference_runtime = await run_in_threadpool(load_cloud_runtime)
    if app.state.extraction_runtime is None:
        app.state.extraction_runtime = await run_in_threadpool(load_runtime)
    try:
        yield
    finally:
        runtime = app.state.cloud_inference_runtime
        app.state.cloud_inference_runtime = None
        if runtime is not None:
            await run_in_threadpool(runtime.close)
        app.state.extraction_runtime = None


app = FastAPI(title="OpenConnect Inference Worker", docs_url=None, redoc_url=None, lifespan=lifespan)
app.state.extraction_runtime = None
app.include_router(extraction_router)
app.include_router(cloud_inference_router)
settings = Settings.from_environment()
engine = FakeInferenceEngine()

WORKER_VERSION = "0.1.0"

# In-memory broker state. Bounded; entries hold metadata only.
_MAX_TERMINAL_TASKS = 512
_tasks: dict[str, dict[str, Any]] = {}
_idempotency: IdempotencyCache[ExecuteResponse] = IdempotencyCache()


def _now_ms() -> int:
    return int(time.time() * 1000)


def _reap_tasks(now_ms: int) -> None:
    """Transition expired claims to 'expired' so admission capacity is reclaimed and bound terminal retention."""
    terminal_ids: list[str] = []
    for task_id, entry in _tasks.items():
        if entry["state"] == "claimed" and entry["lease_expires_at_ms"] <= now_ms:
            entry["state"] = "expired"
            entry["expired_at_ms"] = now_ms
        if entry["state"] in ("completed", "failed", "expired"):
            terminal_ids.append(task_id)
    overflow = len(terminal_ids) - _MAX_TERMINAL_TASKS
    if overflow > 0:
        for task_id in terminal_ids[:overflow]:
            _tasks.pop(task_id, None)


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


def _capabilities(cfg: Settings) -> list[str]:
    if cfg.fake_engine or _real_legs_available(cfg):
        capabilities = advertised_capabilities(
            model_id=cfg.model_id,
            enable_tools=cfg.enable_tools,
            enable_structured_output=cfg.enable_structured_output,
            enable_embeddings=cfg.enable_embeddings,
            fake_engine=cfg.fake_engine,
        )
    else:
        capabilities = []
    if cfg.worker_token and extraction_ready(app):
        capabilities.append("documents.extract")
    return capabilities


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
    if entry["state"] == "expired" or entry["lease_expires_at_ms"] <= _now_ms():
        entry["state"] = "expired"
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="lease_expired")
    if not hmac.compare_digest(
        str(entry["lease_id"]).encode("utf-8", "surrogatepass"),
        lease_id.encode("utf-8", "surrogatepass"),
    ):
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="conflict")


@app.get("/health/live")
def live() -> dict[str, str]:
    return {"status": "live"}


@app.get("/health/ready")
def ready() -> dict[str, object]:
    cfg = _settings()
    if cfg.backend == "existing-local-endpoint" and not cfg.endpoint_url:
        # Fail closed: adapter mode without a configured endpoint is not ready.
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="endpoint_unavailable",
        )
    info, status_code, code = engine_mode.rejection(cfg.fake_engine, cfg.model_device)
    if code is not None:
        raise HTTPException(status_code=status_code or 503, detail=code)
    assert info is not None
    if contributor_gate_blocks(cfg.model_id):
        # Contributor data-use tier without explicit operator approval:
        # fail closed (startup refuses too; see ContributorApprovalError).
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail=CONTRIBUTOR_CODE
        )
    if cfg.fake_engine:
        return {
            "status": "ready",
            "backend": cfg.backend,
            "modelLoaded": cfg.model_id is not None,
            "capabilities": _capabilities(cfg),
            "device": info.effective,
            "deviceRequested": info.requested,
            "provisioning": cfg.provisioning,
            "modelCacheDir": cfg.model_dir,
            "inferenceProvider": cfg.inference_provider,
            "inferenceModel": cfg.model_id,
            "contributorApproved": contributor_approved(),
            **_routing_status(cfg),
        }
    # Real mode: this build ships no local LLM backend, so readiness depends
    # on the opt-in cloud leg. Cloud + local both down -> typed unready.
    if not _real_legs_available(cfg):
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="model_unavailable",
        )
    if cfg.inference_provider == "meta-model-api" and not cloud_module.meta_model_visible(
        origin=cfg.cloud_url or "", api_key=cfg.cloud_api_key or "", model_id=cfg.model_id or "",
        timeout_s=cfg.cloud_timeout_ms / 1000.0,
    ):
        raise HTTPException(status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable")
    return {
        "status": "ready",
        "backend": cfg.backend,
        "modelLoaded": False,
        "capabilities": _capabilities(cfg),
        "device": info.effective,
        "deviceRequested": info.requested,
        "provisioning": cfg.provisioning,
        "modelCacheDir": cfg.model_dir,
        "inferenceProvider": cfg.inference_provider,
        "inferenceModel": cfg.model_id,
        "contributorApproved": contributor_approved(),
        **_routing_status(cfg),
    }


class _LocalLegUnavailable(RuntimeError):
    """Local leg cannot serve (no local engine provisioned in this build)."""


def _routing_status(cfg: Settings) -> dict[str, object]:
    return {
        "routeOrder": cfg.route_order,
        "cloudConfigured": cfg.cloud_url is not None,
        "cloudAvailable": _cloud_leg_available(cfg),
        "localAvailable": False,  # reserved: no local engine in this build
    }


def _cloud_leg_available(cfg: Settings) -> bool:
    return (
        cfg.cloud_url is not None
        and cfg.cloud_api_key is not None
        and not cloud_module.privacy_zone_strict()
    )


def _real_legs_available(cfg: Settings) -> bool:
    return _cloud_leg_available(cfg)


def _try_local_real(cfg: Settings) -> str:
    """Local leg: raises because this build provisions no local engine.

    Kept as a separate function so the routing chain (local-first order,
    cloud-down fallback) is observable and unit-testable, and so a future
    provisioned local backend can serve here without touching the router.
    """
    raise _LocalLegUnavailable("local engine not provisioned in this build")


def _try_cloud_real(cfg: Settings, messages: list, max_tokens: int | None, stream: bool) -> str:
    """Cloud leg. Raises CloudPolicyDenied (terminal) or CloudLegFailed/leg errors."""
    assert cfg.cloud_url is not None and cfg.cloud_api_key is not None
    if cloud_module.privacy_zone_strict():
        # Terminal: strict-local disables the cloud path entirely.
        raise cloud_module.CloudPolicyDenied("privacy_blocked")
    if stream:
        # The cloud leg serves content, not streaming framing.
        raise cloud_module.CloudLegFailed("cloud leg does not serve streaming")
    payload = {
        "messages": [{"role": m.role, "content": m.content} for m in messages],
        "maxTokens": max_tokens,
    }
    url = cfg.cloud_url
    if cfg.inference_provider == "meta-model-api":
        if not cfg.model_id:
            raise cloud_module.CloudLegFailed("invalid Meta inference configuration")
        try:
            url = cloud_module.validate_meta_origin(url)
        except cloud_module.CloudConfigError:
            raise cloud_module.CloudLegFailed("invalid Meta inference configuration") from None
        url = url.rstrip("/")
        if not url.endswith("/chat/completions"):
            url += "/chat/completions"
        payload = {
            "model": cfg.model_id,
            "messages": [{"role": m.role, "content": m.content} for m in messages],
            "store": False,
        }
        payload["max_completion_tokens"] = max_tokens if max_tokens is not None else cfg.max_output_tokens
    response = cloud_module.post_json(
        url=url,
        payload=payload,
        api_key=cfg.cloud_api_key,
        timeout_s=cfg.cloud_timeout_ms / 1000.0,
        max_attempts=1 if cfg.inference_provider == "meta-model-api" else cloud_module.CLOUD_MAX_ATTEMPTS,
        expected_status=200 if cfg.inference_provider == "meta-model-api" else None,
    )
    if cfg.inference_provider == "meta-model-api":
        output, _, _ = cloud_module.parse_meta_chat_response(response, payload["max_completion_tokens"])
    else:
        output = response.get("output")
    if not isinstance(output, str) or not output:
        raise cloud_module.CloudLegFailed("cloud leg returned no output")
    return output


def _ordered_legs(cfg: Settings) -> list[str]:
    if cfg.cloud_url is None:
        return ["local"]
    if cfg.route_order == cloud_module.LOCAL_FIRST:
        return ["local", "cloud"]
    return ["cloud", "local"]


def _execute_real_routed(
    cfg: Settings, messages: list, max_tokens: int | None, stream: bool
) -> str:
    """Route across cloud/local legs. Exhaustion -> 503 model_unavailable."""
    for leg in _ordered_legs(cfg):
        try:
            if leg == "cloud":
                if cfg.cloud_url is None:
                    continue
                return _try_cloud_real(cfg, messages, max_tokens, stream)
            return _try_local_real(cfg)
        except cloud_module.CloudPolicyDenied as exc:
            raise HTTPException(
                status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail=exc.code
            ) from exc
        except (cloud_module.CloudLegFailed, _LocalLegUnavailable) as exc:
            logger.info("Real leg %s failed; trying next leg outcome=%s", leg, type(exc).__name__)
            continue
    raise HTTPException(status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="model_unavailable")


@app.get(
    "/internal/v1/capabilities",
    response_model=CapabilityResponse,
    dependencies=[Depends(authenticate)],
)
def capabilities() -> CapabilityResponse:
    cfg = _settings()
    return CapabilityResponse(
        worker="inference",
        version=WORKER_VERSION,
        backend=cfg.backend,
        engine="fake-bounded" if cfg.fake_engine else "real",
        modelId=cfg.model_id,
        modelRevision=cfg.model_revision,
        modelLoaded=cfg.fake_engine and cfg.model_id is not None,
        capabilities=_capabilities(cfg),
        privacyMode="external-unverified" if not cfg.fake_engine and _cloud_leg_available(cfg) else "strict-local",
    )


@app.post(
    "/internal/v1/execute",
    response_model=ExecuteResponse,
    dependencies=[Depends(authenticate)],
)
def execute(request: ExecuteRequest) -> ExecuteResponse:
    if cloud_mode_blocks_legacy():
        raise HTTPException(status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail="execution unavailable")
    cfg = _settings()
    if cfg.backend == "existing-local-endpoint" and not cfg.endpoint_url:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="endpoint_unavailable",
        )
    _, status_code, code = engine_mode.rejection(cfg.fake_engine, cfg.model_device)
    if code is not None:
        raise HTTPException(status_code=status_code or 503, detail=code)
    if contributor_gate_blocks(cfg.model_id):
        # Contributor data-use tier without explicit operator approval:
        # fail closed on execute as well as at startup/readiness.
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE, detail=CONTRIBUTOR_CODE
        )
    if not cfg.fake_engine:
        return _execute_real_request(cfg, request)
    advertised = _capabilities(cfg)
    unsupported = [c for c in request.input.requestedCapabilities if c not in advertised]
    if unsupported:
        # Truthful discovery: never silently serve an unadvertised capability.
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="capability_unavailable",
        )
    total_input_chars = sum(len(m.content) for m in request.input.messages)
    if total_input_chars > cfg.max_input_chars:
        raise HTTPException(status_code=status.HTTP_400_BAD_REQUEST, detail="invalid_request")

    def run_execution() -> ExecuteResponse:
        output, input_chars = engine.complete(request.input.messages, request.input.maxTokens)
        chunks: list[StreamChunk] | None = None
        capabilities_used = ["chat"]
        if request.input.stream:
            if "stream" not in advertised:  # pragma: no cover - defensive
                raise HTTPException(
                    status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
                    detail="capability_unavailable",
                )
            chunks = engine.stream(request.input.messages, request.input.maxTokens)
            capabilities_used.append("stream")
        # Log metadata only: never message content.
        logger.info(
            "Inference execute request_id=%s backend=%s messages=%d input_chars=%d stream=%s",
            request.requestId,
            cfg.backend,
            len(request.input.messages),
            input_chars,
            request.input.stream,
        )
        return ExecuteResponse(
            schemaVersion="openconnect.v1",
            requestId=request.requestId,
            backend=cfg.backend,
            modelId=cfg.model_id,
            output=output,
            usage=Usage(inputChars=input_chars, outputChars=len(output)),
            capabilitiesUsed=capabilities_used,
            chunks=chunks,
        )

    return _execute_idempotently(request, run_execution)


def _execute_real_request(cfg: Settings, request: ExecuteRequest) -> ExecuteResponse:
    """Real-mode execute: policy checks first, then cloud/local routing."""
    advertised = _capabilities(cfg)
    unsupported = [c for c in request.input.requestedCapabilities if c not in advertised]
    if unsupported:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="capability_unavailable",
        )
    total_input_chars = sum(len(m.content) for m in request.input.messages)
    if total_input_chars > cfg.max_input_chars:
        raise HTTPException(status_code=status.HTTP_400_BAD_REQUEST, detail="invalid_request")

    def run_execution() -> ExecuteResponse:
        output = _execute_real_routed(
            cfg, request.input.messages, request.input.maxTokens, request.input.stream
        )
        # Log metadata only: never message content, never cloud secrets.
        logger.info(
            "Inference execute request_id=%s backend=%s messages=%d input_chars=%d stream=%s",
            request.requestId,
            cfg.backend,
            len(request.input.messages),
            total_input_chars,
            request.input.stream,
        )
        return ExecuteResponse(
            schemaVersion="openconnect.v1",
            requestId=request.requestId,
            backend=cfg.backend,
            modelId=cfg.model_id,
            output=output,
            usage=Usage(inputChars=total_input_chars, outputChars=len(output)),
            capabilitiesUsed=["chat"],
            chunks=None,
        )

    return _execute_idempotently(request, run_execution)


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
    # Store only a short caller-supplied summary, never payload content.
    entry["result_summary"] = request.resultSummary[:256]
    digest = hashlib.sha256(request.resultSummary.encode("utf-8")).hexdigest()[:16]
    logger.info("Task complete task_id=%s summary_sha256_prefix=%s", task_id, digest)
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
