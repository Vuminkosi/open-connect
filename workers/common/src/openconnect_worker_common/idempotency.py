"""Process-local idempotency support for synchronous worker requests."""

from __future__ import annotations

import copy
import hashlib
import json
import math
import threading
import time
from collections import OrderedDict
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from typing import Any, Generic, TypeVar, cast

T = TypeVar("T")

DEFAULT_MAX_ENTRIES = 500
DEFAULT_TTL_SECONDS = 15 * 60
DEFAULT_WAIT_SECONDS = 30.0
IDEMPOTENCY_CONFLICT = "idempotency_conflict"


class IdempotencyConflict(Exception):
    """An idempotency key was already used with different request input."""


class IdempotencyPendingTimeout(Exception):
    """An identical execution is still in progress after the wait limit."""


def request_fingerprint(payload: Mapping[str, Any]) -> str:
    """Hash a JSON-compatible request payload with stable object-key ordering."""
    canonical = json.dumps(payload, ensure_ascii=True, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


@dataclass
class _CacheEntry(Generic[T]):
    fingerprint: str
    response: T
    expires_at: float


@dataclass
class _PendingExecution(Generic[T]):
    fingerprint: str
    completed: threading.Event = field(default_factory=threading.Event)
    response: T | None = None
    error: BaseException | None = None


class IdempotencyCache(Generic[T]):
    """Bounded, expiring response cache with per-key execution coalescing."""

    def __init__(
        self,
        *,
        max_entries: int = DEFAULT_MAX_ENTRIES,
        ttl_seconds: float = DEFAULT_TTL_SECONDS,
        wait_seconds: float = DEFAULT_WAIT_SECONDS,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        if max_entries < 1:
            raise ValueError("max_entries must be positive")
        if not math.isfinite(ttl_seconds) or ttl_seconds <= 0:
            raise ValueError("ttl_seconds must be positive and finite")
        if not math.isfinite(wait_seconds) or wait_seconds <= 0:
            raise ValueError("wait_seconds must be positive and finite")
        self._max_entries = max_entries
        self._ttl_seconds = ttl_seconds
        self._wait_seconds = wait_seconds
        self._clock = clock
        self._lock = threading.Lock()
        self._entries: OrderedDict[str, _CacheEntry[T]] = OrderedDict()
        self._pending: dict[str, _PendingExecution[T]] = {}

    def clear(self) -> None:
        """Clear completed responses while leaving in-flight operations intact."""
        with self._lock:
            self._entries.clear()

    def execute(self, key: str | None, fingerprint: str, operation: Callable[[], T]) -> T:
        """Replay an identical request, reject conflicting input, or execute once."""
        if not key:
            return operation()

        with self._lock:
            self._discard_expired(self._clock())
            entry = self._entries.get(key)
            if entry is not None:
                if entry.fingerprint != fingerprint:
                    raise IdempotencyConflict(IDEMPOTENCY_CONFLICT)
                self._entries.move_to_end(key)
                return copy.deepcopy(entry.response)

            pending = self._pending.get(key)
            if pending is not None:
                if pending.fingerprint != fingerprint:
                    raise IdempotencyConflict(IDEMPOTENCY_CONFLICT)
                owner = False
            else:
                pending = _PendingExecution(fingerprint)
                self._pending[key] = pending
                owner = True

        if not owner:
            if not pending.completed.wait(self._wait_seconds):
                raise IdempotencyPendingTimeout()
            if pending.error is not None:
                raise pending.error
            return copy.deepcopy(cast(T, pending.response))

        try:
            response = operation()
            cached_response = copy.deepcopy(response)
        except BaseException as exc:
            with self._lock:
                pending.error = exc
                if self._pending.get(key) is pending:
                    del self._pending[key]
                pending.completed.set()
            raise

        with self._lock:
            self._discard_expired(self._clock())
            self._entries[key] = _CacheEntry(
                fingerprint=fingerprint,
                response=cached_response,
                expires_at=self._clock() + self._ttl_seconds,
            )
            self._entries.move_to_end(key)
            while len(self._entries) > self._max_entries:
                self._entries.popitem(last=False)
            pending.response = response
            if self._pending.get(key) is pending:
                del self._pending[key]
            pending.completed.set()
        return response

    def _discard_expired(self, now: float) -> None:
        expired = [key for key, entry in self._entries.items() if entry.expires_at <= now]
        for key in expired:
            del self._entries[key]
