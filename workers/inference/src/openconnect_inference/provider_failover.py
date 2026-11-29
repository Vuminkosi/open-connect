"""Provider failover, circuit breaker, and epoch-pinned execution for Cloud inference.

Security and billing invariants:
- Fallback is triggered ONLY on retryable transient failures (429 rate limits,
  5xx upstream errors, connection errors, timeouts, service unavailability).
- Privacy policy denials (CloudPolicyDenied / privacy_blocked) and
  authorization errors (HTTP 401/403) are terminal: ZERO fallback.
- Committed tool actions are NEVER automatically repeated on another provider.
- Provider selection is pinned to the active claim/execution epoch so a single
  claim cannot split execution or incur duplicate billing across providers.
- Local fallback can be disabled (fallback_enabled=False, the Meta-first default).
"""
from __future__ import annotations

import inspect
import threading
import time
import urllib.error
from collections import deque
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from typing import Literal

from openconnect_inference.cloud import CloudLegFailed, CloudPolicyDenied
from openconnect_inference.cloud_execution import (
    InferenceRuntime,
    PreparedInference,
    ProviderInferenceResult,
    ProviderNotDispatched,
    ProviderUsageUnknown,
    _Payload,
)

CircuitState = Literal["closed", "open", "half_open"]

_MAX_EPOCH_RECORDS = 512


class ProviderTransientError(RuntimeError):
    """Retryable transient provider failure before billable/committed side effects."""

    def __init__(self, message: str, *, status_code: int | None = None) -> None:
        super().__init__(message)
        self.status_code = status_code


class ProviderAuthError(RuntimeError):
    """Terminal authentication/authorization failure (401/403): never fall back."""

    def __init__(self, message: str, *, status_code: int) -> None:
        super().__init__(message)
        self.status_code = status_code


class CommittedToolActionError(RuntimeError):
    """A tool action was already committed in this epoch; cannot repeat or fall back."""


@dataclass(frozen=True)
class CircuitBreakerConfig:
    failure_threshold: int = 3
    failure_rate_threshold: float = 0.5
    min_calls_for_rate: int = 5
    window_size: int = 20
    recovery_timeout_s: float = 30.0
    half_open_max_calls: int = 1

    def __post_init__(self) -> None:
        if self.failure_threshold < 1:
            raise ValueError("failure_threshold must be >= 1")
        if not 0.0 < self.failure_rate_threshold <= 1.0:
            raise ValueError("failure_rate_threshold must be in (0, 1]")
        if self.min_calls_for_rate < 1:
            raise ValueError("min_calls_for_rate must be >= 1")
        if self.window_size < 1:
            raise ValueError("window_size must be >= 1")
        if self.recovery_timeout_s <= 0:
            raise ValueError("recovery_timeout_s must be > 0")
        if self.half_open_max_calls < 1:
            raise ValueError("half_open_max_calls must be >= 1")


class CircuitBreaker:
    """Thread-safe closed / open / half_open circuit breaker with rolling failure-rate tracking."""

    def __init__(
        self,
        config: CircuitBreakerConfig | None = None,
        *,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._config = config or CircuitBreakerConfig()
        self._clock = clock
        self._lock = threading.Lock()
        self._state: CircuitState = "closed"
        self._consecutive_failures = 0
        self._window: deque[bool] = deque(maxlen=self._config.window_size)
        self._opened_at: float | None = None
        self._half_open_calls = 0
        self._total_requests = 0
        self._total_successes = 0
        self._total_failures = 0
        self._last_error: str | None = None

    def _refresh_state_locked(self) -> CircuitState:
        if (
            self._state == "open"
            and self._opened_at is not None
            and (self._clock() - self._opened_at) >= self._config.recovery_timeout_s
        ):
            self._state = "half_open"
            self._half_open_calls = 0
        return self._state

    @property
    def state(self) -> CircuitState:
        with self._lock:
            return self._refresh_state_locked()

    def allow_request(self) -> bool:
        with self._lock:
            current = self._refresh_state_locked()
            if current == "closed":
                return True
            if current == "open":
                return False
            # half_open
            if self._half_open_calls < self._config.half_open_max_calls:
                self._half_open_calls += 1
                return True
            return False

    def record_success(self) -> None:
        with self._lock:
            self._total_requests += 1
            self._total_successes += 1
            self._consecutive_failures = 0
            self._window.append(True)
            self._last_error = None
            if self._state in ("half_open", "open"):
                self._state = "closed"
                self._opened_at = None
                self._half_open_calls = 0

    def record_failure(self, reason: str | None = None) -> None:
        with self._lock:
            self._total_requests += 1
            self._total_failures += 1
            self._consecutive_failures += 1
            self._window.append(False)
            self._last_error = reason or "failure"
            current = self._refresh_state_locked()
            if current == "half_open":
                self._state = "open"
                self._opened_at = self._clock()
                self._half_open_calls = 0
                return
            rate = self._failure_rate_locked()
            rate_tripped = (
                len(self._window) >= self._config.min_calls_for_rate
                and rate >= self._config.failure_rate_threshold
            )
            if self._consecutive_failures >= self._config.failure_threshold or rate_tripped:
                self._state = "open"
                self._opened_at = self._clock()
                self._half_open_calls = 0

    def _failure_rate_locked(self) -> float:
        if not self._window:
            return 0.0
        failures = sum(1 for ok in self._window if not ok)
        return round(failures / len(self._window), 4)

    def failure_rate(self) -> float:
        with self._lock:
            return self._failure_rate_locked()

    def snapshot(self) -> dict[str, object]:
        with self._lock:
            current = self._refresh_state_locked()
            return {
                "circuitState": current,
                "healthy": current != "open",
                "failureRate": self._failure_rate_locked(),
                "consecutiveFailures": self._consecutive_failures,
                "totalRequests": self._total_requests,
                "totalSuccesses": self._total_successes,
                "totalFailures": self._total_failures,
                "lastError": self._last_error,
            }


def is_terminal_denial(exc: BaseException) -> bool:
    """True for privacy denials and auth/authorization errors that must NEVER fall back."""
    if isinstance(exc, (CloudPolicyDenied, ProviderAuthError, PermissionError)):
        return True
    if isinstance(exc, CloudLegFailed):
        if getattr(exc, "status_code", None) in (401, 403):
            return True
        if getattr(exc, "retryable", True) is False:
            return True
    if isinstance(exc, urllib.error.HTTPError) and exc.code in (401, 403):
        return True
    return False


def is_retryable_failure(exc: BaseException) -> bool:
    """True ONLY for retryable transient provider failures (429, 5xx, network, timeout)."""
    if is_terminal_denial(exc):
        return False
    if isinstance(
        exc,
        (
            ProviderNotDispatched,
            ProviderUsageUnknown,
            CommittedToolActionError,
            ValueError,
            TypeError,
        ),
    ):
        return False
    if isinstance(exc, ProviderTransientError):
        return True
    if isinstance(exc, CloudLegFailed):
        status_code = getattr(exc, "status_code", None)
        if status_code is not None:
            return status_code == 429 or 500 <= status_code <= 599
        return getattr(exc, "retryable", True) is True
    if isinstance(exc, urllib.error.HTTPError):
        return exc.code == 429 or 500 <= exc.code <= 599
    if isinstance(exc, (urllib.error.URLError, TimeoutError, ConnectionError, OSError)):
        return True
    return False


@dataclass
class ProviderEntry:
    name: str
    runtime: InferenceRuntime
    breaker: CircuitBreaker


@dataclass
class _EpochPin:
    provider_name: str
    committed_tool_action: bool = False
    completed: bool = False


def _has_tool_history(payload: _Payload) -> bool:
    return any(message.role == "tool" for message in payload.input.messages)


def _invoke_prepared(
    prepared: PreparedInference,
    max_output_tokens: int,
    cancel_event: threading.Event | None,
    deadline_monotonic: float | None,
) -> tuple[str, int] | ProviderInferenceResult:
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


class FailoverPrepared:
    """Prepared inference wrapper with epoch-pinned failover and bounded retries."""

    def __init__(
        self,
        runtime: FailoverRuntime,
        payload: _Payload,
        primary_prepared: PreparedInference,
        *,
        epoch_id: str | None,
    ) -> None:
        self._runtime = runtime
        self._payload = payload
        self._primary_prepared = primary_prepared
        self._epoch_id = epoch_id
        self.input_tokens = primary_prepared.input_tokens
        self.input_is_provider_bound = getattr(primary_prepared, "input_is_provider_bound", False)

    def generate(
        self,
        max_output_tokens: int,
        *,
        cancel_event: threading.Event | None = None,
        deadline_monotonic: float | None = None,
    ) -> ProviderInferenceResult:
        return self._runtime._execute_with_failover(
            payload=self._payload,
            primary_prepared=self._primary_prepared,
            max_output_tokens=max_output_tokens,
            epoch_id=self._epoch_id,
            cancel_event=cancel_event,
            deadline_monotonic=deadline_monotonic,
        )


class FailoverRuntime:
    """Primary + configurable fallback provider coordinator with circuit breaking and epoch pinning."""

    def __init__(
        self,
        *,
        primary_name: str,
        primary_runtime: InferenceRuntime,
        fallbacks: Sequence[tuple[str, InferenceRuntime]] = (),
        fallback_enabled: bool = False,
        max_retries_per_provider: int = 1,
        circuit_config: CircuitBreakerConfig | None = None,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        if not primary_name:
            raise ValueError("primary_name is required")
        if not 0 <= max_retries_per_provider <= 3:
            raise ValueError("max_retries_per_provider must be between 0 and 3")
        self._clock = clock
        self._circuit_config = circuit_config or CircuitBreakerConfig()
        self._primary = ProviderEntry(
            name=primary_name,
            runtime=primary_runtime,
            breaker=CircuitBreaker(self._circuit_config, clock=clock),
        )
        self._fallbacks: list[ProviderEntry] = [
            ProviderEntry(
                name=name,
                runtime=rt,
                breaker=CircuitBreaker(self._circuit_config, clock=clock),
            )
            for name, rt in fallbacks
        ]
        self._fallback_enabled = bool(fallback_enabled)
        self._max_retries = max_retries_per_provider
        self._stats_lock = threading.Lock()
        self._fallback_activations = 0
        self._fallback_successes = 0
        self._fallback_failures = 0
        self._terminal_denials = 0
        self._epoch_pins: dict[str, _EpochPin] = {}

        self.model_id = primary_runtime.model_id
        self.model_revision = primary_runtime.model_revision
        self.model_digest = primary_runtime.model_digest

    @property
    def primary_name(self) -> str:
        return self._primary.name

    @property
    def fallback_enabled(self) -> bool:
        return self._fallback_enabled

    def breaker_for(self, provider_name: str) -> CircuitBreaker | None:
        if provider_name == self._primary.name:
            return self._primary.breaker
        for entry in self._fallbacks:
            if entry.name == provider_name:
                return entry.breaker
        return None

    def ready(self) -> bool:
        primary_ready = self._entry_ready(self._primary)
        if primary_ready and self._primary.breaker.state != "open":
            return True
        if self._fallback_enabled:
            for entry in self._fallbacks:
                if entry.breaker.state != "open" and self._entry_ready(entry):
                    return True
        return False

    @staticmethod
    def _entry_ready(entry: ProviderEntry) -> bool:
        ready_fn = getattr(entry.runtime, "ready", None)
        if callable(ready_fn):
            return bool(ready_fn())
        return True

    def close(self) -> None:
        for entry in (self._primary, *self._fallbacks):
            close_fn = getattr(entry.runtime, "close", None)
            if callable(close_fn):
                close_fn()

    def mark_tool_action_committed(self, epoch_id: str) -> None:
        """Record that a tool action has been committed in this epoch (blocks future fallback)."""
        with self._stats_lock:
            pin = self._epoch_pins.get(epoch_id)
            if pin is None:
                self._record_epoch_pin_locked(
                    epoch_id,
                    _EpochPin(provider_name=self._primary.name, committed_tool_action=True),
                )
            else:
                pin.committed_tool_action = True

    def _record_epoch_pin_locked(self, epoch_id: str, pin: _EpochPin) -> None:
        if len(self._epoch_pins) >= _MAX_EPOCH_RECORDS and epoch_id not in self._epoch_pins:
            oldest = next(iter(self._epoch_pins))
            del self._epoch_pins[oldest]
        self._epoch_pins[epoch_id] = pin

    def prepare(
        self,
        payload: _Payload,
        *,
        claim_id: str | None = None,
        reservation_id: str | None = None,
    ) -> FailoverPrepared:
        primary_prepared = self._primary.runtime.prepare(payload)
        epoch_id = None
        if claim_id:
            epoch_id = f"{reservation_id}:{claim_id}" if reservation_id else claim_id
        return FailoverPrepared(self, payload, primary_prepared, epoch_id=epoch_id)

    def _candidate_entries(self, epoch_id: str | None) -> tuple[list[ProviderEntry], bool]:
        """Return ordered candidate providers and whether fallback is blocked by epoch state."""
        pinned_name: str | None = None
        committed_tool = False
        if epoch_id is not None:
            with self._stats_lock:
                pin = self._epoch_pins.get(epoch_id)
                if pin is not None:
                    pinned_name = pin.provider_name
                    committed_tool = pin.committed_tool_action

        if pinned_name is not None:
            for entry in (self._primary, *self._fallbacks):
                if entry.name == pinned_name:
                    return [entry], True
            return [], True

        candidates = [self._primary]
        if self._fallback_enabled and not committed_tool:
            candidates.extend(self._fallbacks)
        return candidates, committed_tool

    def _execute_with_failover(
        self,
        *,
        payload: _Payload,
        primary_prepared: PreparedInference,
        max_output_tokens: int,
        epoch_id: str | None,
        cancel_event: threading.Event | None,
        deadline_monotonic: float | None,
    ) -> ProviderInferenceResult:
        def _aborted() -> bool:
            return (cancel_event is not None and cancel_event.is_set()) or (
                deadline_monotonic is not None and self._clock() >= deadline_monotonic
            )

        if _aborted():
            raise ProviderNotDispatched("generation cancelled before provider dispatch")

        candidates, epoch_locked = self._candidate_entries(epoch_id)
        if not candidates:
            raise ProviderTransientError("no eligible provider available for pinned epoch")

        # Never repeat committed tool actions on a different provider.
        tool_action_committed = epoch_locked or _has_tool_history(payload)
        if tool_action_committed and len(candidates) > 1:
            candidates = [candidates[0]]

        last_exc: BaseException | None = None

        for idx, entry in enumerate(candidates):
            is_fallback = entry.name != self._primary.name
            if _aborted():
                raise ProviderNotDispatched("generation cancelled before provider dispatch")

            if not entry.breaker.allow_request():
                last_exc = ProviderTransientError(f"circuit open for provider {entry.name}")
                if not is_fallback and not self._fallback_enabled:
                    raise last_exc
                continue

            if is_fallback:
                with self._stats_lock:
                    self._fallback_activations += 1

            attempts = 1 + self._max_retries
            for attempt in range(attempts):
                if _aborted():
                    raise ProviderNotDispatched("generation cancelled before provider dispatch")
                try:
                    prepared = (
                        primary_prepared
                        if entry is self._primary
                        else entry.runtime.prepare(payload)
                    )
                    raw_result = _invoke_prepared(
                        prepared,
                        max_output_tokens,
                        cancel_event,
                        deadline_monotonic,
                    )
                except Exception as exc:
                    if is_terminal_denial(exc):
                        with self._stats_lock:
                            self._terminal_denials += 1
                        raise
                    if isinstance(exc, (ProviderNotDispatched, ProviderUsageUnknown, CommittedToolActionError)):
                        if epoch_id is not None and isinstance(exc, (ProviderUsageUnknown, CommittedToolActionError)):
                            with self._stats_lock:
                                self._record_epoch_pin_locked(
                                    epoch_id,
                                    _EpochPin(
                                        provider_name=entry.name,
                                        committed_tool_action=isinstance(exc, CommittedToolActionError),
                                    ),
                                )
                        raise
                    if is_retryable_failure(exc):
                        entry.breaker.record_failure(type(exc).__name__)
                        last_exc = exc
                        if attempt + 1 < attempts and not _aborted():
                            continue
                        if is_fallback:
                            with self._stats_lock:
                                self._fallback_failures += 1
                        break
                    # Non-retryable unexpected error: do not fall back.
                    entry.breaker.record_failure(type(exc).__name__)
                    raise

                # Success: normalize to ProviderInferenceResult and pin epoch.
                entry.breaker.record_success()
                if is_fallback:
                    with self._stats_lock:
                        self._fallback_successes += 1

                if isinstance(raw_result, ProviderInferenceResult):
                    result = ProviderInferenceResult(
                        output=raw_result.output,
                        input_tokens=raw_result.input_tokens,
                        output_tokens=raw_result.output_tokens,
                        finish_reason=raw_result.finish_reason,
                        tool_calls=raw_result.tool_calls,
                        executed_provider=entry.name,
                        fallback_used=is_fallback,
                    )
                else:
                    output_text, out_tokens = raw_result
                    in_tokens = prepared.input_tokens
                    result = ProviderInferenceResult(
                        output=output_text,
                        input_tokens=in_tokens,
                        output_tokens=out_tokens,
                        finish_reason="stop",
                        executed_provider=entry.name,
                        fallback_used=is_fallback,
                    )

                if epoch_id is not None:
                    with self._stats_lock:
                        self._record_epoch_pin_locked(
                            epoch_id,
                            _EpochPin(
                                provider_name=entry.name,
                                committed_tool_action=bool(result.tool_calls) or tool_action_committed,
                                completed=True,
                            ),
                        )
                return result

        if last_exc is not None:
            raise last_exc
        raise ProviderTransientError("all configured inference providers failed")

    def provider_stats(self) -> dict[str, object]:
        with self._stats_lock:
            fallback_activations = self._fallback_activations
            fallback_successes = self._fallback_successes
            fallback_failures = self._fallback_failures
            terminal_denials = self._terminal_denials

        providers: dict[str, dict[str, object]] = {}
        for entry in (self._primary, *self._fallbacks):
            snap = entry.breaker.snapshot()
            snap["name"] = entry.name
            providers[entry.name] = snap

        return {
            "primaryProvider": self._primary.name,
            "fallbackEnabled": self._fallback_enabled,
            "fallbackProviders": [entry.name for entry in self._fallbacks],
            "fallbackActivations": fallback_activations,
            "fallbackSuccesses": fallback_successes,
            "fallbackFailures": fallback_failures,
            "terminalDenials": terminal_denials,
            "providers": providers,
        }
