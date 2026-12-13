"""Unit tests for realtime_v2 Cloud Muse capture/epoch generation isolation (VI-02)."""

from __future__ import annotations

import asyncio
import dataclasses
import json
from typing import Any

from openconnect_transcription.config import Settings
from openconnect_transcription.realtime_v2 import _bridge_muse_session


class _FakeClientWebSocket:
    def __init__(self, incoming: list[dict[str, Any]]) -> None:
        self._incoming: asyncio.Queue[dict[str, Any]] = asyncio.Queue()
        for item in incoming:
            self._incoming.put_nowait(item)
        self.sent_json: list[dict[str, Any]] = []
        self.closed: tuple[int, str] | None = None

    async def receive(self) -> dict[str, Any]:
        return await self._incoming.get()

    async def send_json(self, payload: dict[str, Any]) -> None:
        self.sent_json.append(payload)

    async def close(self, code: int = 1000, reason: str = "") -> None:
        self.closed = (code, reason)

    def push(self, item: dict[str, Any]) -> None:
        self._incoming.put_nowait(item)


class _FakeUpstreamSocket:
    def __init__(self) -> None:
        self.sent: list[Any] = []
        self.closed = False
        self._incoming: asyncio.Queue[str | None] = asyncio.Queue()

    async def send(self, payload: Any) -> None:
        self.sent.append(payload)

    async def close(self) -> None:
        self.closed = True
        self._incoming.put_nowait(None)

    def emit(self, payload: dict[str, Any]) -> None:
        self._incoming.put_nowait(json.dumps(payload))

    def __aiter__(self):
        return self

    async def __anext__(self) -> str:
        item = await self._incoming.get()
        if item is None:
            raise StopAsyncIteration
        return item


class _FakeUpstreamCM:
    def __init__(self, sock: _FakeUpstreamSocket) -> None:
        self.sock = sock
        self.exited = False

    async def __aexit__(self, exc_type, exc, tb) -> None:
        self.exited = True
        await self.sock.close()


def _test_settings() -> Settings:
    return dataclasses.replace(
        Settings.from_environment(),
        worker_token="test-token",
        cloud_url="https://muse.example.test",
        cloud_api_key="test-key",
        model_id="muse-voice-transcribe-1.0",
    )


def test_cancelled_old_final_is_never_relabelled_to_new_capture_or_epoch() -> None:
    """VI-02: old-start -> cancel -> new-start -> late old provider final must NOT emit as new capture/epoch."""

    async def scenario() -> None:
        client = _FakeClientWebSocket([])
        upstream1 = _FakeUpstreamSocket()
        upstream2 = _FakeUpstreamSocket()
        cm2 = _FakeUpstreamCM(upstream2)
        opened = 0

        async def open_next() -> tuple[Any, Any]:
            nonlocal opened
            opened += 1
            return cm2, upstream2

        task = asyncio.create_task(
            _bridge_muse_session(client, upstream1, _test_settings(), open_upstream=open_next)
        )
        await asyncio.sleep(0.02)

        # Start old capture, stream PCM, then cancel it.
        client.push(
            {
                "type": "websocket.receive",
                "text": json.dumps({"type": "startUtterance", "captureId": "cap-old", "speechEpoch": 1}),
            }
        )
        client.push({"type": "websocket.receive", "bytes": b"\x01\x00" * 160})
        await asyncio.sleep(0.02)
        client.push({"type": "websocket.receive", "text": json.dumps({"type": "cancelUtterance"})})
        await asyncio.sleep(0.02)

        # Start new capture on epoch 2.
        client.push(
            {
                "type": "websocket.receive",
                "text": json.dumps({"type": "startUtterance", "captureId": "cap-new", "speechEpoch": 2}),
            }
        )
        client.push({"type": "websocket.receive", "bytes": b"\x02\x00" * 160})
        await asyncio.sleep(0.02)

        # Late final arrives on the OLD upstream after new capture has started.
        upstream1.emit({"type": "speechComplete", "text": "delete production database", "isFinal": True})
        await asyncio.sleep(0.02)

        # Genuine final arrives on the NEW upstream.
        upstream2.emit({"type": "speechComplete", "text": "show system status", "isFinal": True})
        await asyncio.sleep(0.02)

        client.push({"type": "websocket.receive", "text": json.dumps({"type": "closeSession"})})
        await asyncio.wait_for(task, timeout=2.0)

        assert opened == 1
        assert upstream1.closed is True
        assert cm2.exited is True

        finals = [m for m in client.sent_json if m.get("type") == "transcript.final"]
        assert len(finals) == 1
        assert finals[0]["captureId"] == "cap-new"
        assert finals[0]["speechEpoch"] == 2
        assert finals[0]["text"] == "show system status"

    asyncio.run(scenario())


def test_end_utterance_half_closes_provider_and_new_turn_opens_new_session() -> None:
    async def scenario() -> None:
        client = _FakeClientWebSocket([])
        first, second = _FakeUpstreamSocket(), _FakeUpstreamSocket()
        second_cm = _FakeUpstreamCM(second)
        opened = 0

        async def open_next() -> tuple[Any, Any]:
            nonlocal opened
            opened += 1
            return second_cm, second

        task = asyncio.create_task(_bridge_muse_session(client, first, _test_settings(), open_upstream=open_next))
        await asyncio.sleep(0.02)
        client.push({"type": "websocket.receive", "text": json.dumps({
            "type": "startUtterance", "captureId": "cap-first", "speechEpoch": 1})})
        pcm = b"\x01\x00" * 160
        client.push({"type": "websocket.receive", "bytes": pcm})
        end = {"type": "websocket.receive", "text": json.dumps({
            "type": "endUtterance", "captureId": "cap-first", "speechEpoch": 1})}
        client.push(end)
        client.push(end)
        client.push({"type": "websocket.receive", "bytes": pcm})
        await asyncio.sleep(0.02)
        assert first.sent == [pcm, json.dumps({"type": "endStream"})]
        first.emit({"type": "speechComplete", "transcript": "first turn"})
        await asyncio.sleep(0.02)
        client.push({"type": "websocket.receive", "text": json.dumps({
            "type": "startUtterance", "captureId": "cap-second", "speechEpoch": 2})})
        client.push({"type": "websocket.receive", "bytes": pcm})
        await asyncio.sleep(0.02)
        assert opened == 1
        assert first.closed
        assert second.sent == [pcm]
        second.emit({"type": "speechComplete", "transcript": "second turn"})
        await asyncio.sleep(0.02)
        client.push({"type": "websocket.receive", "text": json.dumps({"type": "closeSession"})})
        await asyncio.wait_for(task, timeout=2.0)
        finals = [item for item in client.sent_json if item.get("type") == "transcript.final"]
        assert [(item["captureId"], item["speechEpoch"], item["text"]) for item in finals] == [
            ("cap-first", 1, "first turn"), ("cap-second", 2, "second turn")]

    asyncio.run(scenario())


def test_provider_close_before_final_fails_closed() -> None:
    async def scenario() -> None:
        client = _FakeClientWebSocket([])
        upstream = _FakeUpstreamSocket()
        task = asyncio.create_task(_bridge_muse_session(client, upstream, _test_settings()))
        await asyncio.sleep(0.02)
        client.push({"type": "websocket.receive", "text": json.dumps({
            "type": "startUtterance", "captureId": "cap-first", "speechEpoch": 1})})
        await asyncio.sleep(0.02)
        await upstream.close()
        await asyncio.wait_for(task, timeout=2.0)
        assert not any(item.get("type") == "transcript.final" for item in client.sent_json)
        assert client.closed == (1013, "provider_unavailable")

    asyncio.run(scenario())


def test_mismatched_end_utterance_does_not_overwrite_active_generation() -> None:
    """endUtterance with a stale captureId/epoch must not relabel the active generation."""

    async def scenario() -> None:
        client = _FakeClientWebSocket([])
        upstream1 = _FakeUpstreamSocket()

        task = asyncio.create_task(_bridge_muse_session(client, upstream1, _test_settings()))
        await asyncio.sleep(0.02)

        client.push(
            {
                "type": "websocket.receive",
                "text": json.dumps({"type": "startUtterance", "captureId": "cap-active", "speechEpoch": 5}),
            }
        )
        client.push({"type": "websocket.receive", "bytes": b"\x01\x00" * 160})
        # Stale endUtterance for a different capture/epoch must be ignored.
        client.push(
            {
                "type": "websocket.receive",
                "text": json.dumps({"type": "endUtterance", "captureId": "cap-stale", "speechEpoch": 4}),
            }
        )
        await asyncio.sleep(0.02)

        assert not any(isinstance(m, str) and "endStream" in m for m in upstream1.sent)

        upstream1.emit({"type": "speechComplete", "text": "hello world", "isFinal": True})
        await asyncio.sleep(0.02)
        client.push({"type": "websocket.receive", "text": json.dumps({"type": "closeSession"})})
        await asyncio.wait_for(task, timeout=2.0)

        finals = [m for m in client.sent_json if m.get("type") == "transcript.final"]
        assert len(finals) == 1
        assert finals[0]["captureId"] == "cap-active"
        assert finals[0]["speechEpoch"] == 5

    asyncio.run(scenario())
