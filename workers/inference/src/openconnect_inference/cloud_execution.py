"""Single-use Cloud inference execution boundary for an injected local runtime."""
from __future__ import annotations

import base64
import binascii
import inspect
import json
import os
import re
import threading
import time
from dataclasses import dataclass
from typing import Literal, Protocol
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, ValidationError
from openconnect_inference.cloud_consumption import CloudConsumptionClient, _unique_object


DEFAULT_EXECUTION_DEADLINE_SECONDS = 30.0
_slot = threading.Lock()
_active_lock = threading.Lock()
_active_executions = 0


def active_executions() -> int:
    """Return the number of currently active native inference executions."""
    with _active_lock:
        return _active_executions


def configured_deadline_seconds() -> float:
    raw = os.environ.get("OPENCONNECT_CLOUD_INFERENCE_DEADLINE_SECONDS", "")
    try:
        value = float(raw)
        if 0.05 <= value <= 300.0:
            return value
    except (ValueError, TypeError):
        pass
    return DEFAULT_EXECUTION_DEADLINE_SECONDS


class _Envelope(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    schemaVersion: Literal["openconnect.cloud.worker.inference/v1"]
    reservationId: str
    claimId: str
    payload: str = Field(min_length=4, max_length=174764)
    key: str = Field(min_length=44, max_length=44)


class _Message(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    role: Literal["system", "user", "assistant", "tool"]
    content: str = Field(max_length=32768)
    tool_call_id: str | None = Field(default=None, max_length=256)
    name: str | None = Field(default=None, max_length=256)
    tool_calls: list[dict[str, object]] | None = Field(default=None, max_length=64)


class _Input(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    messages: list[_Message] = Field(min_length=1, max_length=64)
    maxTokens: int = Field(ge=1, le=4096)
    stream: bool
    tools: list[dict[str, object]] | None = Field(default=None, max_length=64)
    tool_choice: str | dict[str, object] | None = None
    response_format: dict[str, object] | None = None


class _Payload(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    schemaVersion: Literal["openconnect.cloud.inference.worker/v1"]
    requestId: str
    modelId: str = Field(min_length=1, max_length=256, pattern=r"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}$")
    input: _Input


@dataclass(frozen=True)
class ProviderInferenceResult:
    """A completion with actual input and output usage reported by a provider."""

    output: str
    input_tokens: int
    output_tokens: int
    finish_reason: str | None = None
    tool_calls: tuple[dict[str, object], ...] | None = None
    executed_provider: str | None = None
    fallback_used: bool = False


class ProviderUsageUnknown(RuntimeError):
    """A provider request may have been charged but its usage is unavailable."""


class ProviderNotDispatched(RuntimeError):
    """The provider was not contacted and no provider usage was incurred."""


class PreparedInference(Protocol):
    input_tokens: int

    def generate(self, max_output_tokens: int) -> tuple[str, int] | ProviderInferenceResult:
        """Generate with a hard output-token limit and return actual output-token usage."""
        ...


class InferenceRuntime(Protocol):
    model_id: str
    model_revision: str
    model_digest: str

    def prepare(self, payload: _Payload) -> PreparedInference:
        """Tokenize the exact prompt locally without running inference or contacting a provider."""
        ...


def _json(data: bytes) -> object:
    def invalid(_: str) -> None:
        raise ValueError("invalid JSON constant")

    return json.loads(data.decode("utf-8"), object_pairs_hook=_unique_object, parse_constant=invalid)


def _decode(value: str) -> bytes:
    decoded = base64.b64decode(value, validate=True)
    if base64.b64encode(decoded).decode("ascii") != value:
        raise ValueError("invalid encoding")
    return decoded


def _valid_id(value: str) -> bool:
    parsed = UUID(value)
    return parsed.int != 0 and re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", value) is not None


def _invoke_prepare(
    runtime: InferenceRuntime,
    payload: _Payload,
    *,
    claim_id: str,
    reservation_id: str,
) -> PreparedInference:
    """Call runtime.prepare with epoch identifiers when supported."""
    try:
        params = inspect.signature(runtime.prepare).parameters
    except (TypeError, ValueError):
        params = {}
    kwargs: dict[str, object] = {}
    if "claim_id" in params:
        kwargs["claim_id"] = claim_id
    if "reservation_id" in params:
        kwargs["reservation_id"] = reservation_id
    if kwargs:
        return runtime.prepare(payload, **kwargs)  # type: ignore[call-arg]
    return runtime.prepare(payload)


def _invoke_generate(
    prepared: PreparedInference,
    max_output_tokens: int,
    cancel_event: threading.Event | None,
    deadline_monotonic: float | None,
) -> tuple[str, int] | ProviderInferenceResult:
    """Call prepared.generate with cooperative cancel/deadline kwargs when supported."""
    try:
        params = inspect.signature(prepared.generate).parameters
    except (TypeError, ValueError):
        params = {}
    kwargs: dict[str, object] = {}
    if "cancel_event" in params:
        kwargs["cancel_event"] = cancel_event
    if "deadline_monotonic" in params:
        kwargs["deadline_monotonic"] = deadline_monotonic
    if kwargs:
        return prepared.generate(max_output_tokens, **kwargs)  # type: ignore[call-arg]
    return prepared.generate(max_output_tokens)


def execute_claimed(
    body: bytes,
    runtime: InferenceRuntime | None,
    client: CloudConsumptionClient | None,
    *,
    cancel_event: threading.Event | None = None,
    deadline_seconds: float | None = None,
) -> dict[str, object] | None:
    """Consume exact payload, enforce budget/deadline/cancellation, then settle once before returning output.

    Capacity accounting (_slot and _active_executions) is never released until native compute returns.
    """
    global _active_executions
    if runtime is None or client is None or not isinstance(body, bytes) or not 0 < len(body) <= 180000:
        return None
    if cancel_event is not None and cancel_event.is_set():
        return None
    if not _slot.acquire(blocking=False):
        return None
    with _active_lock:
        _active_executions += 1
    try:
        effective_deadline = (
            float(deadline_seconds)
            if deadline_seconds is not None and deadline_seconds > 0
            else configured_deadline_seconds()
        )
        deadline_monotonic = time.monotonic() + effective_deadline

        def _is_aborted() -> bool:
            return (cancel_event is not None and cancel_event.is_set()) or time.monotonic() >= deadline_monotonic

        if _is_aborted():
            return None

        envelope = _Envelope.model_validate(_json(body))
        if not _valid_id(envelope.reservationId) or not _valid_id(envelope.claimId):
            return None
        payload_bytes, key = _decode(envelope.payload), _decode(envelope.key)
        if not 0 < len(payload_bytes) <= 131072 or len(key) != 32:
            return None
        payload = _Payload.model_validate(_json(payload_bytes))
        if (not _valid_id(payload.requestId) or payload.modelId != runtime.model_id or payload.input.stream or
                not 0 < sum(len(message.content) for message in payload.input.messages) <= 65536):
            return None
        if _is_aborted():
            return None
        prepared = _invoke_prepare(
            runtime,
            payload,
            claim_id=envelope.claimId,
            reservation_id=envelope.reservationId,
        )
        input_tokens = prepared.input_tokens
        if type(input_tokens) is not int or input_tokens < 0:
            return None
        if _is_aborted():
            return None
        admission = client.consume(envelope.reservationId, envelope.claimId, payload_bytes, key)
        if (not isinstance(admission, dict) or admission.get("status") != "consumed" or
                admission.get("modelId") != payload.modelId or admission.get("modelRevision") != runtime.model_revision or
                admission.get("modelDigest") != runtime.model_digest or type(admission.get("reservedTokens")) is not int):
            return None
        reserved = admission["reservedTokens"]
        if not isinstance(reserved, int) or input_tokens + payload.input.maxTokens > reserved:
            return None

        settled = False

        def _settle_once(in_tokens: int, out_tokens: int) -> bool:
            nonlocal settled
            if settled:
                return False
            settled = True
            clamped_out = max(0, min(out_tokens, payload.input.maxTokens, max(0, reserved - in_tokens)))
            if getattr(prepared, "input_is_provider_bound", False) is True:
                try:
                    client.observe(envelope.reservationId, envelope.claimId, in_tokens, clamped_out)
                except Exception:
                    # Direct settlement can still succeed if observation is temporarily unavailable.
                    pass
            return bool(client.settle(envelope.reservationId, envelope.claimId, in_tokens, clamped_out))

        if _is_aborted():
            _settle_once(0 if getattr(prepared, "input_is_provider_bound", False) is True else input_tokens, 0)
            return None

        try:
            generated = _invoke_generate(
                prepared, payload.input.maxTokens, cancel_event, deadline_monotonic
            )
        except Exception as exc:
            if isinstance(exc, ProviderNotDispatched):
                _settle_once(0, 0)
                return None
            consumed_out = getattr(exc, "output_tokens", 0)
            if type(consumed_out) is not int or consumed_out < 0:
                consumed_out = 0
            ambiguous_provider_error = isinstance(exc, ProviderUsageUnknown) or type(exc).__name__ in (
                "ProviderTransientError",
                "ProviderAuthError",
                "CloudPolicyDenied",
                "CommittedToolActionError",
            )
            if not ambiguous_provider_error and (_is_aborted() or type(exc).__name__ == "GenerationCancelled"):
                _settle_once(input_tokens, consumed_out)
            return None

        if isinstance(generated, ProviderInferenceResult):
            output, actual_input_tokens, output_tokens = generated.output, generated.input_tokens, generated.output_tokens
            if type(actual_input_tokens) is not int or not 0 <= actual_input_tokens <= input_tokens:
                return None
        else:
            output, output_tokens = generated
            actual_input_tokens = input_tokens

        if _is_aborted():
            # Withhold output after cancellation/deadline while settling consumed tokens once.
            safe_out = output_tokens if type(output_tokens) is int and output_tokens >= 0 else 0
            _settle_once(actual_input_tokens, safe_out)
            return None

        if (not isinstance(output, str) or len(output.encode("utf-8")) > 131072 or type(output_tokens) is not int or
                not 0 <= output_tokens <= payload.input.maxTokens or actual_input_tokens + output_tokens > reserved):
            return None
        if not _settle_once(actual_input_tokens, output_tokens):
            return None
        has_tool_calls = (
            isinstance(generated, ProviderInferenceResult)
            and bool(payload.input.tools)
            and bool(generated.tool_calls)
        )
        if isinstance(generated, ProviderInferenceResult) and not output and not has_tool_calls:
            # Provider usage is real, but an empty completion without tool calls is not an answer.
            return None
        result: dict[str, object] = {
            "schemaVersion": "openconnect.cloud.inference.result/v1",
            "requestId": payload.requestId,
            "modelId": payload.modelId,
            "output": output,
            "usage": {"inputTokens": actual_input_tokens, "outputTokens": output_tokens},
        }
        if isinstance(generated, ProviderInferenceResult):
            if generated.finish_reason is not None:
                allowed_reasons = ("stop", "length", "tool_calls") if has_tool_calls else ("stop", "length")
                if generated.finish_reason not in allowed_reasons:
                    return None
                result["finishReason"] = generated.finish_reason
            if has_tool_calls and generated.tool_calls is not None:
                result["toolCalls"] = list(generated.tool_calls)
            if generated.executed_provider is not None:
                result["executedProvider"] = generated.executed_provider
                result["fallbackUsed"] = generated.fallback_used
        return result
    except (ValueError, TypeError, UnicodeError, binascii.Error, ValidationError, RecursionError, AttributeError):
        return None
    except Exception:
        # Runtime failures may contain prompt text; never return or log exception details.
        return None
    finally:
        with _active_lock:
            _active_executions = max(0, _active_executions - 1)
        _slot.release()
