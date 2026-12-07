from __future__ import annotations

import threading
import time
from concurrent.futures import ThreadPoolExecutor

import pytest

from openconnect_worker_common.idempotency import (
    IdempotencyCache,
    IdempotencyConflict,
    IdempotencyPendingTimeout,
    request_fingerprint,
)


def test_duplicate_wait_timeout_keeps_owner_and_replays_result() -> None:
    cache: IdempotencyCache[str] = IdempotencyCache(wait_seconds=0.01)
    started = threading.Event()
    release = threading.Event()
    calls = []

    def operation() -> str:
        calls.append(1)
        started.set()
        assert release.wait(5)
        return "done"

    with ThreadPoolExecutor(max_workers=1) as executor:
        owner = executor.submit(cache.execute, "key", "fingerprint", operation)
        assert started.wait(5)
        try:
            with pytest.raises(IdempotencyPendingTimeout):
                cache.execute("key", "fingerprint", operation)
            assert len(calls) == 1
        finally:
            release.set()
        assert owner.result(timeout=5) == "done"
    assert cache.execute("key", "fingerprint", operation) == "done"
    assert len(calls) == 1


def test_fingerprint_uses_canonical_mapping_order() -> None:
    assert request_fingerprint({"b": 2, "a": 1}) == request_fingerprint({"a": 1, "b": 2})


def test_replays_identical_request_and_rejects_changed_input() -> None:
    cache: IdempotencyCache[dict[str, str]] = IdempotencyCache()
    calls = 0

    def operation() -> dict[str, str]:
        nonlocal calls
        calls += 1
        return {"value": "first"}

    first = cache.execute("key", "fingerprint-a", operation)
    replay = cache.execute("key", "fingerprint-a", operation)
    assert replay == first
    with pytest.raises(IdempotencyConflict):
        cache.execute("key", "fingerprint-b", operation)
    assert calls == 1


def test_expired_entries_are_reexecuted() -> None:
    now = [10.0]
    cache: IdempotencyCache[str] = IdempotencyCache(ttl_seconds=5, clock=lambda: now[0])

    assert cache.execute("one", "one", lambda: "first") == "first"
    now[0] = 14.0
    assert cache.execute("one", "one", lambda: "unexpected") == "first"
    now[0] = 15.0
    assert cache.execute("one", "one", lambda: "refreshed") == "refreshed"


def test_cache_capacity_is_bounded() -> None:
    cache: IdempotencyCache[str] = IdempotencyCache(max_entries=2)

    cache.execute("one", "one", lambda: "first")
    cache.execute("two", "two", lambda: "second")
    cache.execute("three", "three", lambda: "third")
    assert len(cache._entries) == 2
    assert cache.execute("one", "one", lambda: "refreshed") == "refreshed"


def test_failures_are_not_cached() -> None:
    cache: IdempotencyCache[str] = IdempotencyCache()
    calls = 0

    def fail() -> str:
        nonlocal calls
        calls += 1
        raise RuntimeError("temporary failure")

    with pytest.raises(RuntimeError, match="temporary failure"):
        cache.execute("key", "fingerprint", fail)
    assert cache.execute("key", "fingerprint", lambda: "recovered") == "recovered"
    assert calls == 1


def test_concurrent_identical_requests_share_one_execution() -> None:
    cache: IdempotencyCache[dict[str, str]] = IdempotencyCache()
    start = threading.Barrier(3)
    owner_started = threading.Event()
    release_owner = threading.Event()
    calls = 0
    calls_lock = threading.Lock()

    def operation() -> dict[str, str]:
        nonlocal calls
        with calls_lock:
            calls += 1
        owner_started.set()
        assert release_owner.wait(5)
        return {"value": "shared"}

    def invoke() -> dict[str, str]:
        start.wait(timeout=5)
        return cache.execute("key", "fingerprint", operation)

    with ThreadPoolExecutor(max_workers=2) as executor:
        first = executor.submit(invoke)
        second = executor.submit(invoke)
        start.wait(timeout=5)
        assert owner_started.wait(5)
        time.sleep(0.05)
        release_owner.set()
        assert first.result(timeout=5) == {"value": "shared"}
        assert second.result(timeout=5) == {"value": "shared"}

    assert calls == 1


def test_conflicting_request_is_rejected_while_matching_request_is_pending() -> None:
    cache: IdempotencyCache[str] = IdempotencyCache()
    owner_started = threading.Event()
    release_owner = threading.Event()

    def operation() -> str:
        owner_started.set()
        assert release_owner.wait(5)
        return "completed"

    with ThreadPoolExecutor(max_workers=1) as executor:
        owner = executor.submit(cache.execute, "key", "fingerprint-a", operation)
        assert owner_started.wait(5)
        try:
            with pytest.raises(IdempotencyConflict):
                cache.execute("key", "fingerprint-b", lambda: "must not run")
        finally:
            release_owner.set()
        assert owner.result(timeout=5) == "completed"
