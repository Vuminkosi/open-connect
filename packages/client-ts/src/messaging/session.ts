import { normalizeMessagingGatewayUrl } from "./qr-validator.js";
import { MessagingRealtimeAuthorizationError, MessagingRealtimeClient, type MessagingRealtimeOptions, type MessagingWebSocketLike } from "./realtime.js";
import type { MessagingEventReplayResponse } from "./types.js";

/** HTTP and WebSocket dependencies for an authenticated messaging realtime session. */
export interface MessagingRealtimeSessionOptions extends Omit<MessagingRealtimeOptions, "webSocketUrl" | "getWebSocketUrl" | "replaySinceCursor" | "createWebSocket"> {
  readonly gatewayUrl: string;
  readonly allowLoopbackHttp?: boolean;
  readonly getBearerToken?: () => Promise<string | undefined>;
  readonly credentials?: RequestCredentials;
  readonly fetchImpl?: typeof fetch;
  readonly createWebSocket?: (url: string) => MessagingWebSocketLike;
}

/** Creates a profile-bound session that requests a new single-use ticket for each socket. */
export function createMessagingRealtimeSession(options: MessagingRealtimeSessionOptions): MessagingRealtimeClient {
  const base = normalizeMessagingGatewayUrl(options.gatewayUrl, options.allowLoopbackHttp ?? false);
  const fetchImpl = options.fetchImpl ?? globalThis.fetch;
  if (!fetchImpl) throw new Error("Fetch is unavailable.");
  const endpoint = (path: string) => new URL(`openconnect/v1/messaging/${path}`, base);

  async function request(url: URL, method: "GET" | "POST"): Promise<unknown> {
    const token = await options.getBearerToken?.();
    const headers = new Headers({ Accept: "application/json" });
    if (token) headers.set("Authorization", `Bearer ${token}`);
    const response = await fetchImpl(url, {
      method,
      headers,
      credentials: options.credentials ?? "same-origin",
      redirect: "error",
    });
    if (response.status === 401 || response.status === 403) throw new MessagingRealtimeAuthorizationError();
    if (!response.ok) throw new Error(`Messaging request failed (${response.status}).`);
    return response.json() as Promise<unknown>;
  }

  const webSocketUrl = endpoint("realtime");
  webSocketUrl.protocol = webSocketUrl.protocol === "https:" ? "wss:" : "ws:";
  return new MessagingRealtimeClient({
    ...options,
    webSocketUrl: webSocketUrl.toString(),
    createWebSocket: options.createWebSocket ?? (url => new WebSocket(url, "openconnect.messaging.v1") as unknown as MessagingWebSocketLike),
    getWebSocketUrl: async () => {
      const value = await request(endpoint("realtime/ticket"), "POST");
      if (typeof value !== "object" || value === null || !("ticket" in value) || !("expiresAt" in value) ||
          typeof value.ticket !== "string" || !/^[A-Za-z0-9_-]{1,128}$/.test(value.ticket) ||
          typeof value.expiresAt !== "string" || !Number.isFinite(Date.parse(value.expiresAt)) || Date.parse(value.expiresAt) <= Date.now()) {
        throw new Error("Messaging ticket response is invalid or expired.");
      }
      const url = new URL(webSocketUrl);
      url.searchParams.set("ticket", value.ticket);
      return url.toString();
    },
    replaySinceCursor: async cursor => {
      const url = endpoint("events");
      if (cursor) url.searchParams.set("cursor", cursor);
      return await request(url, "GET") as MessagingEventReplayResponse;
    },
  });
}
