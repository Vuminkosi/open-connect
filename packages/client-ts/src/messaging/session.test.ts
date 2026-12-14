import { describe, expect, it, vi } from "vitest";
import { createMessagingRealtimeSession } from "./session.js";
import type { MessagingWebSocketLike } from "./realtime.js";

function socket(): MessagingWebSocketLike {
  return { onopen: null, onmessage: null, onerror: null, onclose: null, close: vi.fn() };
}

describe("authenticated messaging realtime session", () => {
  it("requests fresh single-use tickets and replays using the same scoped credentials", async () => {
    const sockets: MessagingWebSocketLike[] = [];
    const socketUrls: string[] = [];
    const requests: { url: URL; init: RequestInit }[] = [];
    let tickets = 0;
    const fetchImpl: typeof fetch = async (input, init) => {
      const url = new URL(input.toString());
      requests.push({ url, init: init! });
      if (url.pathname.endsWith("/realtime/ticket")) {
        return Response.json({ ticket: `ticket_${++tickets}`, expiresAt: new Date(Date.now() + 30000).toISOString() }, { status: 201 });
      }
      return Response.json({ events: [], nextCursor: "cursor-a", hasMore: false });
    };
    const session = createMessagingRealtimeSession({ gatewayUrl: "https://gateway.example/base/", profileId: "p", profileEpoch: 7,
      isCurrentEpoch: () => true, fetchImpl, getBearerToken: async () => "secret-token", initialCursor: "cursor-0",
      createWebSocket: url => { socketUrls.push(url); const ws = socket(); sockets.push(ws); return ws; } });
    await session.connect();
    sockets[0]!.onopen?.({});
    await vi.waitFor(() => expect(session.currentCursor).toBe("cursor-a"));
    await session.connect();
    expect(socketUrls.map(url => new URL(url).searchParams.get("ticket"))).toEqual(["ticket_1", "ticket_2"]);
    expect(requests.map(request => request.url.pathname)).toEqual([
      "/base/openconnect/v1/messaging/realtime/ticket", "/base/openconnect/v1/messaging/events", "/base/openconnect/v1/messaging/realtime/ticket",
    ]);
    expect(requests[1]!.url.searchParams.get("cursor")).toBe("cursor-0");
    for (const request of requests) {
      expect(new Headers(request.init.headers).get("Authorization")).toBe("Bearer secret-token");
      expect(request.init.redirect).toBe("error");
      expect(request.url.toString()).not.toContain("secret-token");
    }
    session.dispose();
  });

  it("stops on authorization failure and refuses insecure gateways", async () => {
    const make = () => createMessagingRealtimeSession({ gatewayUrl: "https://gateway.example", profileId: "p", profileEpoch: 1,
      isCurrentEpoch: () => true, fetchImpl: async () => new Response(null, { status: 401 }), createWebSocket: socket });
    const session = make();
    await expect(session.connect()).rejects.toThrow("authorization failed");
    expect(session.connectionState).toBe("revoked");
    await session.connect();
    expect(session.connectionState).toBe("revoked");
    session.dispose();
    expect(() => createMessagingRealtimeSession({ gatewayUrl: "http://remote.example", profileId: "p", profileEpoch: 1,
      isCurrentEpoch: () => true, fetchImpl: async () => new Response(), createWebSocket: socket })).toThrow("HTTPS");
  });

  it("stops reconnecting when replay authorization is denied", async () => {
    const ws = socket();
    const session = createMessagingRealtimeSession({ gatewayUrl: "https://gateway.example", profileId: "p", profileEpoch: 1,
      isCurrentEpoch: () => true, fetchImpl: async input => input.toString().includes("/ticket")
        ? Response.json({ ticket: "valid_ticket", expiresAt: new Date(Date.now() + 30000).toISOString() })
        : new Response(null, { status: 403 }), createWebSocket: () => ws });
    await session.connect();
    ws.onopen?.({});
    await vi.waitFor(() => expect(session.connectionState).toBe("revoked"));
    expect(ws.close).toHaveBeenCalledWith(4403, "authorization_failed");
    ws.onclose?.({ code: 4403 });
    expect(session.connectionState).toBe("revoked");
    session.dispose();
  });

  it("rejects expired or malformed tickets before opening a socket", async () => {
    const create = vi.fn(socket);
    const session = createMessagingRealtimeSession({ gatewayUrl: "https://gateway.example", profileId: "p", profileEpoch: 1,
      isCurrentEpoch: () => true, fetchImpl: async () => Response.json({ ticket: "bad&ticket", expiresAt: "2000-01-01T00:00:00Z" }), createWebSocket: create });
    await expect(session.connect()).rejects.toThrow("invalid or expired");
    expect(create).not.toHaveBeenCalled();
    session.dispose();
  });
});
