"""Private HTTP API for the classification worker.

Lease stubs (claim/heartbeat/complete/fail) are minimal in-memory controls
for local development and contract tests; durable fencing lives host-side.
"""

from __future__ import annotations

import hmac
import logging
import os
import time
import uuid
from typing import Annotated

from fastapi import Depends, FastAPI, Header, HTTPException, Request, status
from fastapi.responses import JSONResponse
from starlette.concurrency import run_in_threadpool

from openconnect_classification.config import Settings
from openconnect_classification.cloud_execution import configured_client, execute_cloud
from openconnect_classification.engine import (
    FAKE_WARNING,
    FakeEngine,
    InputTokenLimitError,
    LabelSetUnavailableError,
    LicenseDeniedError,
    ModelUnavailableError,
    RealEngine,
    OnnxEngine,
)
from openconnect_classification import engine_mode
from openconnect_classification.label_sets import (
    DEFAULT_LABEL_SET_VERSION,
    LABEL_SETS,
    get_label_set,
    label_set_versions,
)
from openconnect_classification.manifest import check_readiness
from openconnect_classification.onnx_classifier import BundleUnavailableError, load_bundle
from openconnect_classification.schemas import (
    CapabilitiesResponse,
    Capability,
    ClassifyResult,
    ClaimRequest,
    ClaimResponse,
    CompleteRequest,
    ErrorBody,
    ExecuteRequest,
    ExecuteResponse,
    FailRequest,
    HeartbeatRequest,
)

logger = logging.getLogger("openconnect_classification")
app = FastAPI(title="OpenConnect Classification Worker", docs_url=None, redoc_url=None)
settings = Settings.from_environment()
_fake_engine = FakeEngine()

# taskId -> {leaseId, fencingToken, expiresAt}
_leases: dict[str, dict[str, object]] = {}
LEASE_TTL_SECONDS = 60


@app.get("/health/live")
def live() -> dict[str, str]:
    return {"status": "live"}


def _configured_label_set_valid() -> bool:
    return settings.label_set_version is None or settings.label_set_version in LABEL_SETS


def _resolve_default_label_set(bundle=None) -> str:
    if settings.fake_engine:
        return settings.label_set_version or DEFAULT_LABEL_SET_VERSION
    if bundle is not None:
        return bundle.contract.labelSetVersion
    return settings.label_set_version or DEFAULT_LABEL_SET_VERSION


@app.get("/health/ready")
def ready() -> dict[str, object]:
    info, _, code = engine_mode.rejection(settings.fake_engine, settings.model_device)
    if code is not None:
        return {"status": "unready", "ready": False, "reason": code}
    assert info is not None
    if not _configured_label_set_valid():
        return {"status": "unready", "ready": False, "reason": "label_set_mismatch"}
    device = {"device": info.effective, "deviceRequested": info.requested}
    if settings.fake_engine:
        return {
            "status": "ready",
            "ready": True,
            "engine": "fake",
            "engineWarning": FAKE_WARNING,
            "modelRevision": "fake-0.1.0",
            "labelSetVersion": _resolve_default_label_set(),
            "provisioning": settings.provisioning,
            "modelCacheDir": settings.model_dir.as_posix(),
            **device,
        }
    try:
        bundle = _bundle()
    except BundleUnavailableError:
        return {"status": "unready", "ready": False, "reason": "model_unavailable"}
    if (
        settings.label_set_version is not None
        and settings.label_set_version != bundle.contract.labelSetVersion
    ):
        return {"status": "unready", "ready": False, "reason": "label_set_mismatch"}
    return {
        "status": "ready",
        "ready": True,
        "engine": "real",
        "modelRevision": bundle.contract.revision,
        "labelSetVersion": bundle.contract.labelSetVersion,
        "modelDigest": bundle.bundle_digest,
        **device,
    }


def authenticate(authorization: Annotated[str | None, Header()] = None) -> None:
    token = settings.worker_token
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


def _engine():
    if settings.fake_engine:
        return _fake_engine
    try:
        return OnnxEngine(_bundle())
    except BundleUnavailableError:
        result = check_readiness(settings.model_dir, license_accepted=settings.license_accepted)
        return RealEngine(result.manifest, ready=False, reason=result.reason)


def _bundle():
    if os.environ.get("HF_HUB_OFFLINE") != "1":
        raise BundleUnavailableError("offline mode is required")
    info, _, code = engine_mode.rejection(False, settings.model_device)
    if code is not None or info is None or info.effective != "cpu":
        raise BundleUnavailableError("CPU runtime is required")
    return load_bundle(str(settings.model_dir), os.environ.get("OC_CLASSIFICATION_BUNDLE_SHA256", ""), settings.license_accepted)


@app.get(
    "/internal/v1/capabilities",
    response_model=CapabilitiesResponse,
    dependencies=[Depends(authenticate)],
)
def capabilities() -> CapabilitiesResponse:
    if not _configured_label_set_valid():
        return JSONResponse(status_code=503, content={"status": "unavailable", "reason": "label_set_mismatch"})  # type: ignore[return-value]
    if settings.fake_engine:
        return CapabilitiesResponse(
            engine="fake",
            modelRevision="fake-0.1.0",
            capabilities=[
                Capability(
                    labelSets=label_set_versions(), defaultLabelSet=_resolve_default_label_set()
                )
            ],
            fakeEngineWarning=FAKE_WARNING,
        )
    try:
        bundle = _bundle()
    except BundleUnavailableError:
        return JSONResponse(status_code=503, content={"status": "unavailable"})  # type: ignore[return-value]
    if (
        settings.label_set_version is not None
        and settings.label_set_version != bundle.contract.labelSetVersion
    ):
        return JSONResponse(status_code=503, content={"status": "unavailable", "reason": "label_set_mismatch"})  # type: ignore[return-value]
    return CapabilitiesResponse(
        engine="real",
        modelRevision=bundle.contract.revision,
        modelDigest=bundle.bundle_digest,
        capabilities=[
            Capability(
                labelSets=[bundle.contract.labelSetVersion],
                defaultLabelSet=bundle.contract.labelSetVersion,
            )
        ],
    )


def run_classification(request: ExecuteRequest) -> ExecuteResponse:
    _, status_code, code = engine_mode.rejection(settings.fake_engine, settings.model_device)
    if code is not None:
        return JSONResponse(
            status_code=status_code or status.HTTP_503_SERVICE_UNAVAILABLE,
            content={
                "schemaVersion": "openconnect.v1",
                "taskId": request.taskId,
                "status": "failed",
                "error": {"code": code, "message": code.replace("_", " ")},
            },
        )  # type: ignore[return-value]
    payload = request.input
    text = payload.text or ""
    if payload.inputRef and not payload.text:
        return ExecuteResponse(
            taskId=request.taskId,
            status="failed",
            error=ErrorBody(
                code="input_ref_unresolved", message="inputRef fetch is host-side only"
            ),
        )
    if len(text) > settings.max_text_chars:
        return JSONResponse(
            status_code=status.HTTP_413_REQUEST_ENTITY_TOO_LARGE,
            content={
                "schemaVersion": "openconnect.v1",
                "taskId": request.taskId,
                "status": "failed",
                "error": {"code": "input_too_long", "message": "input exceeds worker limit"},
            },
        )  # type: ignore[return-value]
    engine = _engine()
    if payload.labelSetVersion is not None:
        effective_label_set = payload.labelSetVersion
    elif isinstance(engine, OnnxEngine):
        effective_label_set = engine._classifier.contract.labelSetVersion
    else:
        effective_label_set = _resolve_default_label_set()
    try:
        get_label_set(effective_label_set)
    except KeyError:
        return JSONResponse(
            status_code=status.HTTP_422_UNPROCESSABLE_ENTITY,
            content={
                "schemaVersion": "openconnect.v1",
                "taskId": request.taskId,
                "status": "failed",
                "error": {
                    "code": "label_set_unknown",
                    "message": f"unknown labelSetVersion: {effective_label_set}",
                },
            },
        )  # type: ignore[return-value]
    try:
        outcome = engine.classify(
            text,
            label_set_version=effective_label_set,
            threshold=payload.threshold,
            max_labels=payload.maxLabels,
            locale_hint=payload.localeHint,
        )
    except LabelSetUnavailableError as exc:
        return JSONResponse(
            status_code=status.HTTP_422_UNPROCESSABLE_ENTITY,
            content={
                "schemaVersion": "openconnect.v1",
                "taskId": request.taskId,
                "status": "failed",
                "error": {
                    "code": "label_set_unavailable",
                    "message": str(exc),
                },
            },
        )  # type: ignore[return-value]
    except LicenseDeniedError:
        return JSONResponse(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            content={
                "schemaVersion": "openconnect.v1",
                "taskId": request.taskId,
                "status": "failed",
                "error": {"code": "license_denied", "message": "model license not accepted"},
            },
        )  # type: ignore[return-value]
    except ModelUnavailableError:
        return JSONResponse(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            content={
                "schemaVersion": "openconnect.v1",
                "taskId": request.taskId,
                "status": "failed",
                "error": {"code": "model_unavailable", "message": "model unavailable"},
            },
        )  # type: ignore[return-value]
    except InputTokenLimitError:
        return JSONResponse(status_code=413, content={"schemaVersion": "openconnect.v1", "taskId": request.taskId,
            "status": "failed", "error": {"code": "input_too_long", "message": "input exceeds model token limit"}})  # type: ignore[return-value]
    except Exception:
        # Model exceptions and caller-supplied task IDs may contain request content.
        logger.error("Classification failed unexpectedly")
        return ExecuteResponse(
            taskId=request.taskId,
            status="failed",
            error=ErrorBody(code="invalid_request", message="classification failed"),
        )
    return ExecuteResponse(
        taskId=request.taskId,
        status="completed",
        result=ClassifyResult(
            labels=outcome.labels,
            scores=outcome.scores,
            abstained=outcome.abstained,
            modelRevision=outcome.model_revision,
            modelDigest=outcome.model_digest,
            labelSetVersion=effective_label_set,
            engine=outcome.engine,  # type: ignore[arg-type]
            engineWarning=FAKE_WARNING if outcome.engine == "fake" else None,
        ),
    )


@app.post(
    "/internal/v1/execute",
    response_model=ExecuteResponse,
    dependencies=[Depends(authenticate)],
)
def execute(request: ExecuteRequest) -> ExecuteResponse:
    try:
        if configured_client() is not None:
            raise HTTPException(status_code=503, detail="execution unavailable")
    except HTTPException:
        raise
    except Exception:
        raise HTTPException(status_code=503, detail="execution unavailable") from None
    return run_classification(request)


def _cloud_runtime():
    try:
        client = configured_client()
        if client is None or settings.fake_engine or not _configured_label_set_valid():
            return None
        _, _, rejection = engine_mode.rejection(settings.fake_engine, settings.model_device)
        if rejection is not None:
            return None
        bundle = _bundle()
        if (
            settings.label_set_version is not None
            and settings.label_set_version != bundle.contract.labelSetVersion
        ):
            return None
        return client, bundle
    except Exception:
        return None


@app.post("/internal/cloud/v1/classification/execute", dependencies=[Depends(authenticate)])
async def cloud_execute(request: Request):
    if request.headers.get("content-type", "").lower() != "application/json" or "content-encoding" in request.headers:
        raise HTTPException(status_code=415, detail="unsupported media type")
    body = bytearray()
    try:
        async for chunk in request.stream():
            if len(body) + len(chunk) > 180000:
                raise HTTPException(status_code=413, detail="request too large")
            body.extend(chunk)
        runtime = await run_in_threadpool(_cloud_runtime)
        if runtime is None:
            raise HTTPException(status_code=503, detail="execution unavailable")
        client, bundle = runtime
        result = await run_in_threadpool(
            execute_cloud,
            bytes(body),
            client,
            run_classification,
            settings.max_text_chars,
            served_label_set=bundle.contract.labelSetVersion,
            model_revision=bundle.contract.revision,
            model_digest=bundle.bundle_digest,
        )
        if result is None:
            raise HTTPException(status_code=503, detail="execution unavailable")
        return result
    except HTTPException:
        raise
    except Exception:
        raise HTTPException(status_code=503, detail="execution unavailable") from None
    finally:
        body[:] = b"\0" * len(body)


@app.get("/internal/cloud/v1/classification/ready", dependencies=[Depends(authenticate)])
def cloud_ready():
    try:
        runtime = _cloud_runtime()
        if runtime is None:
            return JSONResponse(status_code=503, content={"status": "unavailable"})
        client, _bundle_obj = runtime
        deployment = client.ready_deployment()
        if deployment is not None:
            return {"status": "ready", "deploymentId": deployment}
    except Exception:
        pass
    return JSONResponse(status_code=503, content={"status": "unavailable"})


def _valid_lease(task_id: str, lease_id: str) -> bool:
    lease = _leases.get(task_id)
    if lease is None:
        return False
    if lease.get("leaseId") != lease_id:
        return False
    if float(lease.get("expiresAtEpoch", 0)) < time.time():  # type: ignore[arg-type]
        return False
    return True


@app.post("/internal/v1/claim", response_model=ClaimResponse, dependencies=[Depends(authenticate)])
def claim(request: ClaimRequest) -> ClaimResponse:
    lease_id = uuid.uuid4().hex
    fencing = int(time.time() * 1000)
    expires = time.time() + LEASE_TTL_SECONDS
    _leases[request.taskId] = {
        "leaseId": lease_id,
        "fencingToken": fencing,
        "expiresAtEpoch": expires,
    }
    return ClaimResponse(
        taskId=request.taskId,
        leaseId=lease_id,
        fencingToken=fencing,
        expiresAt=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(expires)),
    )


@app.post("/internal/v1/heartbeat", dependencies=[Depends(authenticate)])
def heartbeat(request: HeartbeatRequest) -> dict[str, object]:
    if not _valid_lease(request.taskId, request.leaseId):
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="lease_expired")
    lease = _leases[request.taskId]
    expires = time.time() + LEASE_TTL_SECONDS
    lease["expiresAtEpoch"] = expires
    return {"taskId": request.taskId, "leaseId": request.leaseId, "renewed": True}


@app.post("/internal/v1/complete", dependencies=[Depends(authenticate)])
def complete(request: CompleteRequest) -> dict[str, object]:
    if not _valid_lease(request.taskId, request.leaseId):
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="lease_expired")
    _leases.pop(request.taskId, None)
    return {"taskId": request.taskId, "committed": True}


@app.post("/internal/v1/fail", dependencies=[Depends(authenticate)])
def fail(request: FailRequest) -> dict[str, object]:
    if not _valid_lease(request.taskId, request.leaseId):
        raise HTTPException(status_code=status.HTTP_409_CONFLICT, detail="lease_expired")
    _leases.pop(request.taskId, None)
    return {"taskId": request.taskId, "failed": True, "code": request.code}
