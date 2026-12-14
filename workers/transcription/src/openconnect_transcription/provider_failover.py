"""Provider failover, circuit breaker, and epoch-pinned selection for transcription.

Enforces:
- Configurable primary provider (default ``meta-model-api``) and optional local
  fallback (``local-whisper``), disabled by default in Meta-first mode.
- Per-provider circuit breaker (``closed`` / ``open`` / ``half_open``) with
  failure-rate tracking and bounded recovery probing.
- Fallback ONLY on retryable transient failures (HTTP 429, 5xx, timeouts,
  connection errors, service outages). Privacy denials (``privacy_blocked``),
  auth failures (401/403), and client errors (4xx) are terminal: zero fallback.
- Active voice capture epoch pinning so a single utterance epoch never splits
  across two providers or emits duplicate final transcripts.
- Thread-safe statistics snapshot for ``/health/ready`` and
  ``GET /internal/v1/providers/stats``.
"""

from __future__ import annotations

from collections import OrderedDict
from collections.abc import Callable
from dataclasses import dataclass
import threading
import time
from typing import Any, Literal

CircuitState = Literal["closed", "open", "half_open"]

META_PROVIDER_ID = "meta-model-api"
LOCAL_PROVIDER_ID = "local-whisper"
FAKE_PROVIDER_ID = "fake-bounded"

RETRYABLE_HTTP_STATUSES = frozenset({429, 500, 502, 503, 504})
TERMINAL_HTTP_STATUSES = frozenset({400, 401, 403, 404, 409, 413, 415, 422})


class ProviderFailoverError(RuntimeError):
    """Base error raised by provider failover operations."""


class ProviderTerminalError(ProviderFailoverError):
    """Non-retryable error (privacy policy denial, 401/403 auth, 4xx invalid input)."""

    def __init__(self, code: str, *, status_code: int | None = None, reason: str | None = None) -> None:
        super().__init__(reason or code)
        self.code = code
        self.status_code = status_code
        self.reason = reason or code


class ProviderTransientError(ProviderFailoverError):
    """Retryable transient provider error (429, 5xx, timeout, connection/outage)."""

    def __init__(
        self,
        reason: str,
        *,
        status_code: int | None = None,
        retryable: bool = True,
    ) -> None:
        super().__init__(reason)
        self.reason = reason
        self.status_code = status_code
        self.retryable = retryable


class ProviderCircuitOpenError(ProviderTransientError):
    """Raised when a provider's circuit breaker is open and not ready to probe."""

    def __init__(self, provider: str) -> None:
        super().__init__(f"circuit_open:{provider}", status_code=503, retryable=True)
        self.provider = provider


class EpochPinConflictError(ProviderFailoverError):
    """Raised when attempting to switch providers mid-epoch."""

    def __init__(self, epoch_key: str, pinned_provider: str, requested_provider: str) -> None:
        super().__init__(
            f"epoch {epoch_key} is pinned to {pinned_provider}, cannot switch to {requested_provider}"
        )
        self.epoch_key = epoch_key
        self.pinned_provider = pinned_provider
        self.requested_provider = requested_provider


def is_retryable_status(status_code: int | None) -> bool:
    """Return True ONLY for 429 and 5xx transient HTTP status codes."""
    if status_code is None:
        return False
    return status_code == 429 or 500 <= status_code <= 599


@dataclass
class CircuitBreakerConfig:
    failure_threshold: int = 3
    recovery_timeout_s: float = 30.0
    half_open_max_probes: int = 1
    max_retries: int = 1
    retry_backoff_s: float = 0.05
    max_pinned_epochs: int = 1024


@dataclass
class _ProviderCircuit:
    provider: str
    state: CircuitState = "closed"
    consecutive_failures: int = 0
    total_requests: int = 0
    success_count: int = 0
    failure_count: int = 0
    fallback_count: int = 0
    half_open_probes_in_flight: int = 0
    opened_at_monotonic: float | None = None
    last_failure_reason: str | None = None
    last_failure_at_ms: int | None = None
    last_success_at_ms: int | None = None

    @property
    def failure_rate(self) -> float:
        if self.total_requests <= 0:
            return 0.0
        return round(self.failure_count / self.total_requests, 4)


@dataclass(frozen=True)
class FailoverExecutionResult:
    value: Any
    executed_provider: str
    fallback_used: bool
    attempts: int


class ProviderFailoverManager:
    """Thread-safe provider failover, circuit breaker, and epoch-pinning coordinator."""

    def __init__(
        self,
        *,
        config: CircuitBreakerConfig | None = None,
        clock: Callable[[], float] | None = None,
        wall_clock_ms: Callable[[], int] | None = None,
    ) -> None:
        self._config = config or CircuitBreakerConfig()
        self._clock = clock or time.monotonic
        self._wall_clock_ms = wall_clock_ms or (lambda: int(time.time() * 1000))
        self._lock = threading.Lock()
        self._circuits: dict[str, _ProviderCircuit] = {}
        self._executed_counts: dict[str, int] = {}
        self._total_requests: int = 0
        self._total_fallbacks: int = 0
        self._pinned_epochs: OrderedDict[str, str] = OrderedDict()

    @property
    def config(self) -> CircuitBreakerConfig:
        return self._config

    def reset(self) -> None:
        """Reset all circuit state, counters, and pinned epochs (for tests)."""
        with self._lock:
            self._circuits.clear()
            self._executed_counts.clear()
            self._total_requests = 0
            self._total_fallbacks = 0
            self._pinned_epochs.clear()

    def _get_circuit_unlocked(self, provider: str) -> _ProviderCircuit:
        circuit = self._circuits.get(provider)
        if circuit is None:
            circuit = _ProviderCircuit(provider=provider)
            self._circuits[provider] = circuit
        return circuit

    def _refresh_state_unlocked(self, circuit: _ProviderCircuit, now: float) -> CircuitState:
        if circuit.state == "open" and circuit.opened_at_monotonic is not None:
            if now - circuit.opened_at_monotonic >= self._config.recovery_timeout_s:
                circuit.state = "half_open"
                circuit.half_open_probes_in_flight = 0
        return circuit.state

    def circuit_state(self, provider: str) -> CircuitState:
        with self._lock:
            circuit = self._get_circuit_unlocked(provider)
            return self._refresh_state_unlocked(circuit, self._clock())

    def allow_request(self, provider: str) -> bool:
        """Check whether a request may be sent to ``provider`` (transitioning open->half_open)."""
        with self._lock:
            circuit = self._get_circuit_unlocked(provider)
            now = self._clock()
            state = self._refresh_state_unlocked(circuit, now)
            if state == "closed":
                return True
            if state == "open":
                return False
            # half_open: allow bounded concurrent probes
            if circuit.half_open_probes_in_flight < self._config.half_open_max_probes:
                circuit.half_open_probes_in_flight += 1
                return True
            return False

    def record_success(self, provider: str, *, fallback_used: bool = False) -> None:
        with self._lock:
            circuit = self._get_circuit_unlocked(provider)
            circuit.total_requests += 1
            circuit.success_count += 1
            circuit.consecutive_failures = 0
            circuit.state = "closed"
            circuit.opened_at_monotonic = None
            circuit.half_open_probes_in_flight = 0
            circuit.last_success_at_ms = self._wall_clock_ms()
            if fallback_used:
                circuit.fallback_count += 1
                self._total_fallbacks += 1
            self._total_requests += 1
            self._executed_counts[provider] = self._executed_counts.get(provider, 0) + 1

    def record_failure(self, provider: str, reason: str, *, count_as_request: bool = True) -> CircuitState:
        with self._lock:
            circuit = self._get_circuit_unlocked(provider)
            now = self._clock()
            if count_as_request:
                circuit.total_requests += 1
                self._total_requests += 1
            circuit.failure_count += 1
            circuit.consecutive_failures += 1
            circuit.last_failure_reason = reason[:128]
            circuit.last_failure_at_ms = self._wall_clock_ms()
            if circuit.state == "half_open":
                circuit.half_open_probes_in_flight = max(0, circuit.half_open_probes_in_flight - 1)
                circuit.state = "open"
                circuit.opened_at_monotonic = now
            elif circuit.consecutive_failures >= self._config.failure_threshold:
                circuit.state = "open"
                circuit.opened_at_monotonic = now
            return circuit.state

    def record_fallback(self, target_provider: str) -> None:
        with self._lock:
            circuit = self._get_circuit_unlocked(target_provider)
            circuit.fallback_count += 1
            self._total_fallbacks += 1

    def pin_epoch(self, epoch_key: str, provider: str) -> str:
        """Pin ``epoch_key`` to ``provider`` if unpinned, or enforce existing pin."""
        with self._lock:
            existing = self._pinned_epochs.get(epoch_key)
            if existing is not None:
                if existing != provider:
                    raise EpochPinConflictError(epoch_key, existing, provider)
                self._pinned_epochs.move_to_end(epoch_key)
                return existing
            self._pinned_epochs[epoch_key] = provider
            while len(self._pinned_epochs) > self._config.max_pinned_epochs:
                self._pinned_epochs.popitem(last=False)
            return provider

    def get_pinned_provider(self, epoch_key: str) -> str | None:
        with self._lock:
            return self._pinned_epochs.get(epoch_key)

    def release_epoch(self, epoch_key: str) -> None:
        with self._lock:
            self._pinned_epochs.pop(epoch_key, None)

    def snapshot(
        self,
        *,
        primary_provider: str,
        fallback_provider: str | None,
        local_fallback_enabled: bool,
        provider_availability: dict[str, bool] | None = None,
    ) -> dict[str, Any]:
        """Return a JSON-serializable telemetry snapshot of provider health and failover stats."""
        availability = provider_availability or {}
        with self._lock:
            now = self._clock()
            known_providers = list(
                dict.fromkeys(
                    [
                        primary_provider,
                        *( [fallback_provider] if fallback_provider else [] ),
                        *availability.keys(),
                        *self._circuits.keys(),
                    ]
                )
            )
            providers_out: dict[str, dict[str, Any]] = {}
            for name in known_providers:
                circuit = self._get_circuit_unlocked(name)
                state = self._refresh_state_unlocked(circuit, now)
                configured = availability.get(name, False)
                healthy = configured and state != "open"
                providers_out[name] = {
                    "provider": name,
                    "configured": configured,
                    "healthy": healthy,
                    "circuitState": state,
                    "totalRequests": circuit.total_requests,
                    "successCount": circuit.success_count,
                    "failureCount": circuit.failure_count,
                    "failureRate": circuit.failure_rate,
                    "consecutiveFailures": circuit.consecutive_failures,
                    "fallbackCount": circuit.fallback_count,
                    "lastFailureReason": circuit.last_failure_reason,
                    "lastFailureAtMs": circuit.last_failure_at_ms,
                }
            total_requests = self._total_requests
            total_fallbacks = self._total_fallbacks
            fallback_rate = round(total_fallbacks / total_requests, 4) if total_requests > 0 else 0.0
            return {
                "worker": "transcription",
                "primaryProvider": primary_provider,
                "fallbackProvider": fallback_provider if local_fallback_enabled else None,
                "localFallbackEnabled": local_fallback_enabled,
                "totalRequests": total_requests,
                "totalFallbacks": total_fallbacks,
                "fallbackRate": fallback_rate,
                "activePinnedEpochs": len(self._pinned_epochs),
                "executedProviders": dict(self._executed_counts),
                "providers": providers_out,
            }
