"""Cloud execution envelope validation and single-use admission."""

from __future__ import annotations

import base64
import binascii
from functools import lru_cache
import json
import os
from pathlib import Path
from typing import Callable
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, ValidationError

from openconnect_classification.cloud_consumption import CloudConsumptionClient, _unique_object
from openconnect_classification.label_sets import get_label_set
from openconnect_classification.schemas import ExecuteRequest, ExecuteResponse


class CloudEnvelope(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)

    schemaVersion: str
    reservationId: UUID
    claimId: UUID
    payload: str = Field(min_length=4, max_length=174764)
    key: str = Field(min_length=44, max_length=44)


@lru_cache(maxsize=1)
def configured_client() -> CloudConsumptionClient | None:
    enabled = os.environ.get("OPENCONNECT_CLOUD_CONSUMPTION_ENABLED", "false").lower()
    if enabled == "false":
        return None
    if enabled != "true":
        raise ValueError("invalid cloud consumption configuration")
    values = [os.environ.get(name) for name in (
        "OPENCONNECT_CLOUD_AUTHORITY_ORIGIN", "OPENCONNECT_CLOUD_AUTHORITY_CA_FILE",
        "OPENCONNECT_CLOUD_WORKER_CERT_FILE", "OPENCONNECT_CLOUD_WORKER_KEY_FILE",
    )]
    if not all(values):
        raise ValueError("incomplete cloud consumption configuration")
    origin, ca, cert, key = values
    assert origin is not None and ca is not None and cert is not None and key is not None
    return CloudConsumptionClient(origin, Path(ca), Path(cert), Path(key))


def _decode(value: str) -> bytes:
    decoded = base64.b64decode(value, validate=True)
    if base64.b64encode(decoded).decode("ascii") != value:
        raise ValueError("noncanonical encoding")
    return decoded


def _parse_json(data: bytes) -> object:
    def invalid_constant(_: str) -> None:
        raise ValueError("invalid JSON constant")

    return json.loads(data.decode("utf-8"), object_pairs_hook=_unique_object, parse_constant=invalid_constant)


def execute_cloud(
    body: bytes,
    client: CloudConsumptionClient | None,
    execute: Callable[[ExecuteRequest], ExecuteResponse],
    max_text_chars: int,
    *,
    served_label_set: str,
    model_revision: str,
    model_digest: str,
) -> ExecuteResponse | None:
    """Validate envelope, payload, and served label set before consuming the claim once.

    Post-consume failure semantics:
    Single-use claims cannot be refunded once consumed. If execution fails or returns a
    non-completed, fake-engine, or mismatched response after ``consume`` succeeds, this
    function fails closed by returning ``None`` (HTTP 503) without releasing any result.
    """
    if (
        client is None
        or not isinstance(served_label_set, str)
        or not served_label_set
        or not isinstance(model_revision, str)
        or not model_revision.strip()
        or not isinstance(model_digest, str)
        or not model_digest.strip()
    ):
        return None
    try:
        envelope = CloudEnvelope.model_validate(_parse_json(body), strict=False)
        if envelope.schemaVersion != "openconnect.cloud.worker.classification/v1":
            return None
        payload = _decode(envelope.payload)
        key = _decode(envelope.key)
        if len(key) != 32 or not 0 < len(payload) <= 131072:
            return None
        request = ExecuteRequest.model_validate(_parse_json(payload))
        if (
            request.input.text is None
            or len(request.input.text) > max_text_chars
            or request.input.inputRef is not None
            or request.leaseId is not None
        ):
            return None
        if UUID(request.taskId).int == 0:
            return None
        effective_label_set = request.input.labelSetVersion or served_label_set
        get_label_set(effective_label_set)
        if effective_label_set != served_label_set:
            return None
        if client.consume(str(envelope.reservationId), str(envelope.claimId), payload, key) != "consumed":
            return None
    except (ValueError, TypeError, UnicodeError, binascii.Error, ValidationError, RecursionError, KeyError):
        return None
    try:
        response = execute(request)
    except Exception:
        return None
    if not isinstance(response, ExecuteResponse):
        return None
    result = response.result
    if (
        response.schemaVersion != "openconnect.v1"
        or response.taskId != request.taskId
        or response.status != "completed"
        or response.error is not None
        or result is None
        or result.engine != "real"
        or result.engineWarning is not None
        or result.labelSetVersion != effective_label_set
        or result.modelRevision != model_revision
        or result.modelDigest != model_digest
    ):
        return None
    return response
