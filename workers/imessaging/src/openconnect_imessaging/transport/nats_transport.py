"""NATS JetStream OC_MESSAGING and Core live gateway subject helpers.

No network I/O is performed on import. Live broker publication uses ``nats-py``
when connected; missing broker connections fail closed unless an explicit
test-only in-memory queue mode is opted in.
"""

from __future__ import annotations

import asyncio
import json
import logging
import re
import threading
from collections import deque
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import Any, Protocol

from nats.js.api import StorageType
from openconnect_worker_common.transport.nats import NatsSettings, NatsStreamConfig

logger = logging.getLogger(__name__)

MESSAGING_STREAM_NAME = "OC_MESSAGING"
DURABLE_SUBJECT_PREFIX = "oc.v1.messaging.durable"
LIVE_SUBJECT_PREFIX = "oc.v1.messaging.live"

MESSAGING_STREAM_CONFIG = NatsStreamConfig(
    name=MESSAGING_STREAM_NAME,
    subjects=(f"{DURABLE_SUBJECT_PREFIX}.>",),
)

_SAFE_SUBJECT_TOKEN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$")


class BrokerUnavailableError(RuntimeError):
    """Raised when NATS broker transport is unavailable."""


class QueueFullError(RuntimeError):
    """Raised when the bounded outbound dispatch queue is saturated."""


def _validate_subject_token(value: str, label: str) -> str:
    if not _SAFE_SUBJECT_TOKEN.match(value):
        raise ValueError(f"invalid NATS {label} token: {value!r}")
    return value


def live_gateway_subject(tenant_id: str, gateway_id: str) -> str:
    """Return validated Core NATS subject ``oc.v1.messaging.live.<tenant>.<gateway>``."""
    tenant = _validate_subject_token(tenant_id, "tenant")
    gateway = _validate_subject_token(gateway_id, "gateway")
    return f"{LIVE_SUBJECT_PREFIX}.{tenant}.{gateway}"


def durable_subject(tenant_id: str, event_kind: str) -> str:
    """Return validated JetStream subject ``oc.v1.messaging.durable.<tenant>.<kind>``."""
    tenant = _validate_subject_token(tenant_id, "tenant")
    kind = _validate_subject_token(event_kind, "event_kind")
    return f"{DURABLE_SUBJECT_PREFIX}.{tenant}.{kind}"


@dataclass(frozen=True)
class PublishedMessage:
    """Record of an opaque message dispatched to a NATS subject."""

    subject: str
    payload_bytes: bytes
    durable: bool = False


class BrokerPublisher(Protocol):
    """Protocol for an injectable synchronous or fake broker publisher."""

    def publish(self, subject: str, payload: bytes, *, durable: bool = False) -> None: ...

    def is_connected(self) -> bool: ...


class MessagingNatsTransport:
    """Bounded NATS messaging transport with strict subject validation, async lifecycle, and fail-closed readiness."""

    def __init__(
        self,
        settings: NatsSettings,
        *,
        max_queue_depth: int = 1024,
        publisher: BrokerPublisher | None = None,
        allow_in_memory_queue: bool = False,
        user: str | None = None,
        password: str | None = None,
    ) -> None:
        self._settings = settings.validated()
        self._max_queue_depth = max_queue_depth
        self._publisher = publisher
        self._allow_in_memory_queue = allow_in_memory_queue
        if bool(user) != bool(password):
            raise ValueError("NATS user and password must be supplied together")
        self._user = user
        self._password = password
        self._lock = threading.Lock()
        self._queue: deque[PublishedMessage] = deque()
        self._nc: Any | None = None
        self._js: Any | None = None
        self._subscriptions: list[Any] = []
        self._loop: asyncio.AbstractEventLoop | None = None
        self._connected = False

    @property
    def stream_config(self) -> NatsStreamConfig:
        return MESSAGING_STREAM_CONFIG

    @property
    def is_available(self) -> bool:
        if self._publisher is not None:
            return self._publisher.is_connected()
        if self._nc is not None:
            return bool(self._connected and getattr(self._nc, "is_connected", False))
        return False

    @property
    def queue_depth(self) -> int:
        with self._lock:
            return len(self._queue)

    async def connect(
        self,
        *,
        connect_timeout: float = 5.0,
        verify_stream: bool = True,
    ) -> None:
        """Establish a real async NATS connection and verify JetStream availability."""
        if self._publisher is not None:
            if not self._publisher.is_connected():
                raise BrokerUnavailableError("Injected NATS publisher is disconnected")
            return

        try:
            import nats
        except ImportError as exc:  # pragma: no cover - nats-py is a runtime dependency
            raise BrokerUnavailableError("nats-py runtime dependency is not installed") from exc

        nc = await nats.connect(
            servers=[self._settings.url],
            connect_timeout=connect_timeout,
            allow_reconnect=True,
            max_reconnect_attempts=-1,
            user=self._user,
            password=self._password,
        )
        js = nc.jetstream()
        if verify_stream:
            try:
                if not await self._stream_ready(js):
                    raise BrokerUnavailableError("Required JetStream stream has incompatible configuration")
            except BaseException:
                await nc.close()
                raise

        self._nc = nc
        self._js = js
        self._loop = asyncio.get_running_loop()
        self._connected = True

    @staticmethod
    async def _stream_ready(js: Any) -> bool:
        try:
            info = await asyncio.wait_for(js.stream_info(MESSAGING_STREAM_NAME), timeout=2.0)
            return (info.config.storage == StorageType.FILE
                    and set(info.config.subjects or []) == set(MESSAGING_STREAM_CONFIG.subjects))
        except Exception:  # noqa: BLE001 - any probe failure means unavailable
            return False

    async def is_ready_async(self) -> bool:
        """Probe the broker and required durable stream without treating connectivity as readiness."""
        if not self.is_available:
            return False
        if self._publisher is not None:
            return False  # The publisher interface cannot attest JetStream configuration.
        return self._js is not None and await self._stream_ready(self._js)

    async def subscribe(
        self,
        subject: str,
        handler: Callable[[Any], Awaitable[None]],
        *,
        queue: str = "",
    ) -> Any:
        """Subscribe to a NATS subject on the active async broker connection."""
        if self._nc is None or not self.is_available:
            raise BrokerUnavailableError("Cannot subscribe: NATS broker is not connected")
        sub = await self._nc.subscribe(subject, queue=queue, cb=handler)
        self._subscriptions.append(sub)
        return sub

    async def drain_and_close(self) -> None:
        """Drain subscriptions and close the active NATS connection cleanly."""
        self._connected = False
        subs = list(self._subscriptions)
        self._subscriptions.clear()
        for sub in subs:
            try:
                await sub.unsubscribe()
            except Exception as exc:  # noqa: BLE001 - continue closing remaining subscriptions
                logger.warning("NATS unsubscribe failed: %s", type(exc).__name__)

        nc = self._nc
        self._nc = None
        self._js = None
        self._loop = None
        if nc is not None:
            try:
                await nc.drain()
            except Exception as exc:  # noqa: BLE001 - attempt close after any drain failure
                logger.warning("NATS drain failed: %s", type(exc).__name__)
                try:
                    await nc.close()
                except Exception as close_exc:  # noqa: BLE001 - shutdown must finish
                    logger.warning("NATS close failed: %s", type(close_exc).__name__)

    def publish_live(self, tenant_id: str, gateway_id: str, envelope: dict[str, Any]) -> str:
        """Publish an opaque envelope to Core NATS subject ``oc.v1.messaging.live.<tenant>.<gateway>``."""
        subject = live_gateway_subject(tenant_id, gateway_id)
        data = json.dumps(envelope, separators=(",", ":"), sort_keys=True).encode("utf-8")
        self._dispatch(subject, data, durable=False)
        return subject

    def publish_durable(self, tenant_id: str, event_kind: str, envelope: dict[str, Any]) -> str:
        """Publish an opaque envelope to JetStream subject ``oc.v1.messaging.durable.<tenant>.<kind>``."""
        subject = durable_subject(tenant_id, event_kind)
        data = json.dumps(envelope, separators=(",", ":"), sort_keys=True).encode("utf-8")
        self._dispatch(subject, data, durable=True)
        return subject

    async def publish_live_async(
        self, tenant_id: str, gateway_id: str, envelope: dict[str, Any]
    ) -> str:
        """Async publish to Core NATS live gateway subject."""
        subject = live_gateway_subject(tenant_id, gateway_id)
        data = json.dumps(envelope, separators=(",", ":"), sort_keys=True).encode("utf-8")
        await self._dispatch_async(subject, data, durable=False)
        return subject

    async def publish_durable_async(
        self, tenant_id: str, event_kind: str, envelope: dict[str, Any]
    ) -> str:
        """Async publish to JetStream durable subject, awaiting PUBACK."""
        subject = durable_subject(tenant_id, event_kind)
        data = json.dumps(envelope, separators=(",", ":"), sort_keys=True).encode("utf-8")
        await self._dispatch_async(subject, data, durable=True)
        return subject

    async def _dispatch_async(self, subject: str, payload: bytes, *, durable: bool) -> None:
        if self._publisher is not None:
            if not self._publisher.is_connected():
                raise BrokerUnavailableError("NATS broker is disconnected")
            self._publisher.publish(subject, payload, durable=durable)
            return

        if self._nc is not None and self.is_available:
            try:
                if durable:
                    if self._js is None:
                        raise BrokerUnavailableError("JetStream context is not initialized")
                    await self._js.publish(subject, payload)
                else:
                    await self._nc.publish(subject, payload)
                    await self._nc.flush(timeout=5)
            except BrokerUnavailableError:
                raise
            except Exception as exc:
                raise BrokerUnavailableError("NATS publication failed") from exc
            return

        if not self._allow_in_memory_queue:
            raise BrokerUnavailableError("NATS broker publisher is not connected")

        with self._lock:
            if len(self._queue) >= self._max_queue_depth:
                raise QueueFullError("IMessaging outbound queue limit exceeded")
            self._queue.append(
                PublishedMessage(subject=subject, payload_bytes=payload, durable=durable)
            )

    def _dispatch(self, subject: str, payload: bytes, *, durable: bool) -> None:
        if self._publisher is not None:
            if not self._publisher.is_connected():
                raise BrokerUnavailableError("NATS broker is disconnected")
            self._publisher.publish(subject, payload, durable=durable)
            return

        if self._nc is not None and self.is_available and self._loop is not None:
            coro = (
                self._js.publish(subject, payload)
                if durable and self._js is not None
                else self._nc.publish(subject, payload)
            )
            fut = asyncio.run_coroutine_threadsafe(coro, self._loop)
            fut.result(timeout=5.0)
            return

        if not self._allow_in_memory_queue:
            raise BrokerUnavailableError("NATS broker publisher is not connected")

        with self._lock:
            if len(self._queue) >= self._max_queue_depth:
                raise QueueFullError("IMessaging outbound queue limit exceeded")
            self._queue.append(
                PublishedMessage(subject=subject, payload_bytes=payload, durable=durable)
            )

    def drain_queued(self) -> list[PublishedMessage]:
        """Drain locally buffered messages (used only when explicit test queue mode is enabled)."""
        with self._lock:
            items = list(self._queue)
            self._queue.clear()
            return items
