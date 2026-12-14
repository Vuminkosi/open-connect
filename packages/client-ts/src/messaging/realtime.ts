import type {
  MessagingConnectionState,
  MessagingEventEnvelope,
  MessagingEventReplayResponse,
} from "./types.js";

/** Indicates that the current device or credentials are no longer authorized. */
export class MessagingRealtimeAuthorizationError extends Error {
  constructor() {
    super("Messaging realtime authorization failed.");
    this.name = "MessagingRealtimeAuthorizationError";
  }
}

export interface MessagingWebSocketLike {
  onopen: ((event: unknown) => void) | null;
  onmessage: ((event: { data: unknown }) => void) | null;
  onerror: ((event: unknown) => void) | null;
  onclose: ((event: { code?: number; reason?: string }) => void) | null;
  close(code?: number, reason?: string): void;
}

export interface MessagingRealtimeOptions {
  readonly webSocketUrl: string;
  readonly profileId: string;
  readonly profileEpoch: number;
  readonly isCurrentEpoch: (epoch: number, profileId: string) => boolean;
  readonly createWebSocket: (url: string) => MessagingWebSocketLike;
  /** Obtains a fresh single-use ticket URL for every connection attempt. */
  readonly getWebSocketUrl?: () => Promise<string>;
  readonly replaySinceCursor?: (
    cursor: string | undefined
  ) => Promise<MessagingEventReplayResponse>;
  readonly initialCursor?: string;
  readonly baseReconnectDelayMs?: number;
  readonly maxReconnectDelayMs?: number;
  readonly onEvent?: (event: MessagingEventEnvelope) => void;
  readonly onStateChange?: (state: MessagingConnectionState) => void;
}

/**
 * Profile-epoch-fenced realtime WebSocket client with cursor replay,
 * event-ID deduplication, and bounded exponential backoff with jitter.
 * Late callbacks from a superseded profile or epoch are dropped silently.
 */
export class MessagingRealtimeClient {
  private readonly options: MessagingRealtimeOptions;
  private readonly seenEventIds = new Set<string>();
  private readonly seenOrder: string[] = [];
  private static readonly maxSeenEvents = 4096;
  private socket: MessagingWebSocketLike | null = null;
  private cursor: string | undefined;
  private state: MessagingConnectionState = "disconnected";
  private reconnectAttempts = 0;
  private reconnectTimer: ReturnType<typeof setTimeout> | null = null;
  private disposed = false;
  private generation = 0;
  private replayPromise: Promise<number> | null = null;

  constructor(options: MessagingRealtimeOptions) {
    this.options = options;
    this.cursor = options.initialCursor;
  }

  get currentCursor(): string | undefined {
    return this.cursor;
  }

  get connectionState(): MessagingConnectionState {
    return this.state;
  }

  async connect(): Promise<void> {
    if (this.disposed || this.state === "revoked" || !this.isFencedActive()) {
      return;
    }

    const generation = ++this.generation;
    this.replayPromise = null;
    if (this.reconnectTimer !== null) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
    this.socket?.close(1000, "connection_replaced");
    this.setState("connecting");
    let url: string;
    try {
      url = this.options.getWebSocketUrl ? await this.options.getWebSocketUrl() : this.options.webSocketUrl;
    } catch (error) {
      if (this.isCurrentGeneration(generation)) {
        this.setState(error instanceof MessagingRealtimeAuthorizationError ? "revoked" : "error");
      }
      throw error;
    }
    if (!this.isCurrentGeneration(generation)) return;
    const ws = this.options.createWebSocket(url);
    this.socket = ws;
    const isCurrentSocket = () => this.isCurrentGeneration(generation) && this.socket === ws;

    ws.onopen = () => {
      if (!isCurrentSocket()) {
        ws.close(1000, "stale_connection");
        return;
      }
      this.reconnectAttempts = 0;
      this.setState("connected");
      void this.catchUpFromCursor().catch((error: unknown) => {
        if (isCurrentSocket()) {
          const denied = error instanceof MessagingRealtimeAuthorizationError;
          this.setState(denied ? "revoked" : "error");
          ws.close(denied ? 4403 : 1011, denied ? "authorization_failed" : "replay_failed");
        }
      });
    };

    ws.onmessage = (msg) => {
      if (!isCurrentSocket() || typeof msg.data !== "string") return;
      try {
        const envelope = JSON.parse(msg.data) as MessagingEventEnvelope;
        this.handleEnvelope(envelope);
        if (this.state === "revoked") ws.close(4403, "device_revoked");
      } catch {
        this.setState("error");
        ws.close(1011, "event_processing_failed");
      }
    };

    ws.onerror = () => {
      if (isCurrentSocket()) this.setState("error");
    };

    ws.onclose = (ev) => {
      if (!isCurrentSocket()) return;
      this.socket = null;
      if (ev.code === 4401 || ev.code === 4403 || this.state === "revoked") {
        this.setState("revoked");
        return;
      }
      this.scheduleReconnect();
    };
  }

  catchUpFromCursor(): Promise<number> {
    if (this.replayPromise) return this.replayPromise;
    const generation = this.generation;
    const replay = this.replayFromCursor(generation);
    this.replayPromise = replay;
    void replay.finally(() => {
      if (this.replayPromise === replay) this.replayPromise = null;
    }).catch(() => {});
    return replay;
  }

  private async replayFromCursor(generation: number): Promise<number> {
    if (!this.options.replaySinceCursor || !this.isCurrentGeneration(generation)) return 0;
    let delivered = 0;
    let hasMore = true;
    while (hasMore && this.isCurrentGeneration(generation)) {
      const previousCursor = this.cursor;
      const page = await this.options.replaySinceCursor(previousCursor);
      if (!this.isCurrentGeneration(generation)) return delivered;
      if (!Array.isArray(page.events) || typeof page.hasMore !== "boolean" ||
          (page.events.length > 0 && !page.nextCursor) ||
          (page.hasMore && (!page.nextCursor || page.nextCursor === previousCursor))) {
        throw new Error("Invalid replay page or cursor.");
      }
      for (const envelope of page.events) {
        if (!envelope || typeof envelope.eventId !== "string" || !envelope.eventId) {
          throw new Error("Invalid replay event.");
        }
        if (this.handleEnvelope(envelope)) delivered++;
      }
      if (page.nextCursor) this.cursor = page.nextCursor;
      hasMore = page.hasMore;
    }
    return delivered;
  }

  dispose(): void {
    if (this.disposed) {
      return;
    }
    this.disposed = true;
    this.generation++;
    if (this.reconnectTimer !== null) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
    if (this.socket) {
      try {
        this.socket.close(1000, "client_disposed");
      } catch {
        // Ignore close failures during teardown.
      }
      this.socket = null;
    }
    this.state = "disconnected";
  }

  private isFencedActive(): boolean {
    return this.options.isCurrentEpoch(
      this.options.profileEpoch,
      this.options.profileId
    );
  }

  private isCurrentGeneration(generation: number): boolean {
    return !this.disposed && this.state !== "revoked" && this.generation === generation && this.isFencedActive();
  }

  private handleEnvelope(envelope: MessagingEventEnvelope): boolean {
    if (!this.isFencedActive() || this.disposed) {
      return false;
    }
    if (!envelope || typeof envelope.eventId !== "string" || envelope.eventId.length === 0) {
      return false;
    }
    if (this.seenEventIds.has(envelope.eventId)) {
      return false;
    }
    this.options.onEvent?.(envelope);
    this.seenEventIds.add(envelope.eventId);
    this.seenOrder.push(envelope.eventId);
    if (this.seenOrder.length > MessagingRealtimeClient.maxSeenEvents) {
      this.seenEventIds.delete(this.seenOrder.shift()!);
    }
    if (envelope.type === "messaging.device.revoked") {
      this.setState("revoked");
    }
    return true;
  }

  private scheduleReconnect(): void {
    this.setState("reconnecting");
    const base = this.options.baseReconnectDelayMs ?? 500;
    const max = this.options.maxReconnectDelayMs ?? 30_000;
    const exp = Math.min(max, base * 2 ** Math.min(this.reconnectAttempts, 8));
    const jitter = Math.floor(Math.random() * Math.max(50, Math.floor(exp * 0.25)));
    this.reconnectAttempts++;

    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      void this.connect().catch(() => {
        if (!this.disposed && this.state !== "revoked" && this.isFencedActive()) this.scheduleReconnect();
      });
    }, exp + jitter);
  }

  private setState(next: MessagingConnectionState): void {
    if (this.state === next) {
      return;
    }
    this.state = next;
    this.options.onStateChange?.(next);
  }
}
