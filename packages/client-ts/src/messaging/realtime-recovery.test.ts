import { describe, expect, it, vi } from "vitest";
import { MessagingRealtimeClient, type MessagingWebSocketLike } from "./realtime.js";
import type { MessagingEventEnvelope } from "./types.js";

function event(id: string, cursor: string): MessagingEventEnvelope {
  return { schemaVersion: 1, eventId: id, type: "messaging.message.committed", tenantId: "tenant", conversationId: "conversation", sequence: 1, cursor, occurredAt: "2026-01-01T00:00:00Z", payloadJson: "{}" };
}

function socket(): MessagingWebSocketLike {
  return { onopen: null, onmessage: null, onerror: null, onclose: null, close: vi.fn() };
}

describe("messaging replay recovery", () => {
  it("keeps the durable cursor when a live event arrives during replay", async () => {
    let release!: (page: { events: MessagingEventEnvelope[]; nextCursor: string; hasMore: boolean }) => void;
    const pending = new Promise<{ events: MessagingEventEnvelope[]; nextCursor: string; hasMore: boolean }>(resolve => { release = resolve; });
    const ws = socket();
    const delivered: string[] = [];
    const client = new MessagingRealtimeClient({ webSocketUrl: "wss://example", profileId: "p", profileEpoch: 1, isCurrentEpoch: () => true,
      createWebSocket: () => ws, initialCursor: "durable-0", replaySinceCursor: () => pending, onEvent: item => delivered.push(item.eventId) });
    await client.connect();
    ws.onopen?.({});
    ws.onmessage?.({ data: JSON.stringify(event("live", "untrusted-live-cursor")) });
    expect(client.currentCursor).toBe("durable-0");
    release({ events: [event("live", "durable-1"), event("older", "durable-2")], nextCursor: "durable-2", hasMore: false });
    await vi.waitFor(() => expect(client.currentCursor).toBe("durable-2"));
    expect(delivered).toEqual(["live", "older"]);
    client.dispose();
  });

  it("does not mark a failed callback as delivered or advance its replay page", async () => {
    let calls = 0;
    const client = new MessagingRealtimeClient({ webSocketUrl: "wss://example", profileId: "p", profileEpoch: 1, isCurrentEpoch: () => true,
      createWebSocket: socket, initialCursor: "start", replaySinceCursor: async () => ({ events: [event("e", "next")], nextCursor: "next", hasMore: false }),
      onEvent: () => { if (++calls === 1) throw new Error("application failed"); } });
    await expect(client.catchUpFromCursor()).rejects.toThrow("application failed");
    expect(client.currentCursor).toBe("start");
    await expect(client.catchUpFromCursor()).resolves.toBe(1);
    expect(client.currentCursor).toBe("next");
    expect(calls).toBe(2);
    client.dispose();
  });

  it("rejects a replay page that cannot advance without acknowledging it", async () => {
    const onEvent = vi.fn();
    const client = new MessagingRealtimeClient({ webSocketUrl: "wss://example", profileId: "p", profileEpoch: 1, isCurrentEpoch: () => true,
      createWebSocket: socket, initialCursor: "start", replaySinceCursor: async () => ({ events: [event("e", "start")], nextCursor: "start", hasMore: true }), onEvent });
    await expect(client.catchUpFromCursor()).rejects.toThrow("Invalid replay page or cursor");
    expect(client.currentCursor).toBe("start");
    expect(onEvent).not.toHaveBeenCalled();
    client.dispose();
  });

  it("does not apply an old connection's replay response after reconnect", async () => {
    let release!: (page: { events: MessagingEventEnvelope[]; nextCursor: string; hasMore: boolean }) => void;
    const pending = new Promise<{ events: MessagingEventEnvelope[]; nextCursor: string; hasMore: boolean }>(resolve => { release = resolve; });
    const sockets: MessagingWebSocketLike[] = [];
    let requests = 0;
    const received: string[] = [];
    const client = new MessagingRealtimeClient({ webSocketUrl: "wss://example", profileId: "p", profileEpoch: 1, isCurrentEpoch: () => true,
      createWebSocket: () => { const ws = socket(); sockets.push(ws); return ws; },
      replaySinceCursor: async () => ++requests === 1 ? pending : { events: [event("new", "new-cursor")], nextCursor: "new-cursor", hasMore: false },
      onEvent: item => received.push(item.eventId) });
    await client.connect();
    sockets[0]!.onopen?.({});
    await client.connect();
    sockets[1]!.onopen?.({});
    await vi.waitFor(() => expect(client.currentCursor).toBe("new-cursor"));
    release({ events: [event("old", "old-cursor")], nextCursor: "old-cursor", hasMore: false });
    await Promise.resolve();
    await Promise.resolve();
    expect(client.currentCursor).toBe("new-cursor");
    expect(received).toEqual(["new"]);
    client.dispose();
  });

  it("fences old sockets and obtains a fresh URL for each connection", async () => {
    const sockets: MessagingWebSocketLike[] = [];
    const urls: string[] = [];
    let tickets = 0;
    const received: string[] = [];
    const client = new MessagingRealtimeClient({ webSocketUrl: "wss://unused", profileId: "p", profileEpoch: 1, isCurrentEpoch: () => true,
      getWebSocketUrl: async () => `wss://example?ticket=${++tickets}`,
      createWebSocket: url => { urls.push(url); const ws = socket(); sockets.push(ws); return ws; },
      onEvent: item => received.push(item.eventId) });
    await client.connect();
    await client.connect();
    sockets[0]!.onmessage?.({ data: JSON.stringify(event("old", "old")) });
    sockets[1]!.onmessage?.({ data: JSON.stringify(event("new", "new")) });
    expect(urls).toEqual(["wss://example?ticket=1", "wss://example?ticket=2"]);
    expect(received).toEqual(["new"]);
    expect(client.currentCursor).toBeUndefined();
    client.dispose();
  });
});
