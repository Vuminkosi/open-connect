import type {
  Capability,
  ReadyHostCapability,
  CreateTaskRequest,
  OpenConnectErrorCode,
  RequestOptions,
  SessionCloseEvent,
  SessionEvent,
  SessionEventTicket,
  SessionRegistration,
  TaskRecord,
} from "./types.js";

/**
 * Typed error raised for non-2xx OpenConnect HTTP responses and for
 * client-side transport failures. `code` is always snake_case.
 */
export class OpenConnectError extends Error {
  readonly code: OpenConnectErrorCode;
  readonly status: number;
  readonly correlationId?: string;
  readonly retryable: boolean;
  readonly closeCode?: number;

  constructor(
    code: OpenConnectErrorCode,
    message: string,
    options?: {
      status?: number;
      correlationId?: string;
      retryable?: boolean;
      closeCode?: number;
    },
  ) {
    super(message);
    this.name = "OpenConnectError";
    this.code = code;
    this.status = options?.status ?? 0;
    if (options?.correlationId !== undefined) {
      this.correlationId = options.correlationId;
    }
    this.retryable = options?.retryable ?? false;
    if (options?.closeCode !== undefined) {
      this.closeCode = options.closeCode;
    }
  }
}

/** Minimal fetch surface the client depends on (browser + Node 24 global fetch). */
export type FetchImpl = (
  input: string | URL,
  init?: RequestInit,
) => Promise<Response>;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isRegisteredFrame(frame: unknown): frame is Record<string, unknown> {
  return isRecord(frame) && frame["type"] === "registered";
}

/**
 * The host sends the canonical SessionEvent shape on UUID session routes and the
 * legacy EventRecord shape (`sessionId`, `sequence`, `type`, `data`) on ULID routes.
 */
function isLegacyEventRecordShape(frame: unknown): boolean {
  return (
    isRecord(frame) &&
    typeof frame["sessionId"] === "string" &&
    typeof frame["sequence"] === "number" &&
    Number.isInteger(frame["sequence"]) &&
    typeof frame["type"] === "string" &&
    typeof frame["data"] === "string"
  );
}

function isSessionEventShape(frame: unknown): boolean {
  return isCanonicalEventShape(frame) || isLegacyEventRecordShape(frame);
}

function isCanonicalEventShape(frame: unknown): boolean {
  return (
    isRecord(frame) &&
    typeof frame["eventId"] === "string" &&
    typeof frame["eventType"] === "string" &&
    typeof frame["sessionId"] === "string" &&
    typeof frame["sequence"] === "number" &&
    Number.isInteger(frame["sequence"]) &&
    typeof frame["occurredAt"] === "string" &&
    isRecord(frame["payload"])
  );
}

/** Minimal WebSocket surface the client depends on (browser + Node 24). */
export interface EventSocket {
  addEventListener(type: "message" | "error" | "close", listener: (ev: unknown) => void): void;
  close(): void;
}

export type WebSocketFactory = (url: string, protocols?: string | string[]) => EventSocket;

export interface OpenConnectClientOptions {
  /** e.g. "https://host/openconnect/v1". Trailing slash is stripped. */
  baseUrl?: string;
  /** Normalized alias for baseUrl matching the registration spec. */
  apiBaseUrl?: string;
  /** Explicit WebSocket endpoint or base URL (e.g. "wss://example.test/openconnect/v1/events"). */
  eventUrl?: string;
  /** Bearer token sent as `Authorization: Bearer <token>` when set. */
  token?: string;
  /** Default per-request deadline in milliseconds. Unset means no client-side timeout. */
  timeoutMs?: number;
  /** Override for tests / custom transports. Defaults to globalThis.fetch. */
  fetchImpl?: FetchImpl;
  /** Override for tests. Defaults to globalThis.WebSocket. */
  websocketImpl?: WebSocketFactory;
  defaultHeaders?: Record<string, string>;
}

export interface CreateTaskInput {
  clientTaskId: string;
  message?: string | null;
  sessionId?: string | null;
}

const IDEMPOTENCY_HEADER = "Idempotency-Key";

/** Problem-type slug for stored events lacking genuine canonical identity. */
const LEGACY_PROBLEM_SLUG = "legacy-event-without-canonical-identity";

/** All-zeros UUID-D: the string equivalent of an empty session id. */
const EMPTY_UUID_D = "00000000-0000-0000-0000-000000000000";

/** RFC 6455 close reason maximum length in characters/bytes. */
const MAX_CLOSE_REASON_LENGTH = 123;

const TICKET_RE = /^[A-Za-z0-9_-]{1,128}$/;

function statusToCode(
  status: number,
  bodyCode?: string,
  options?: { path?: string | undefined; bodyType?: string | undefined },
): OpenConnectErrorCode {
  if (bodyCode !== undefined) {
    const known: OpenConnectErrorCode[] = [
      "task_not_found",
      "session_not_found",
      "unauthorized",
      "forbidden",
      "tool_not_allowed",
      "approval_required",
      "capability_unavailable",
      "privacy_blocked",
      "invalid_request",
      "conflict",
      "rate_limited",
      "legacy_event_without_identity",
      "unprocessable_entity",
      "request_aborted",
      "request_timeout",
      "stream_closed",
    ];
    if ((known as string[]).includes(bodyCode)) return bodyCode as OpenConnectErrorCode;
  }
  if (options?.bodyType?.includes(LEGACY_PROBLEM_SLUG) === true) {
    return "legacy_event_without_identity";
  }
  switch (status) {
    case 401:
      return "unauthorized";
    case 403:
      return "forbidden";
    case 404:
      return options?.path?.startsWith("/sessions/") === true
        ? "session_not_found"
        : "task_not_found";
    case 409:
      return "conflict";
    case 422:
      return "unprocessable_entity";
    case 429:
      return "rate_limited";
    case 503:
      return "capability_unavailable";
    default:
      return "invalid_request";
  }
}

/** Pre-fetch guard for event replay/subscribe: non-empty session id, non-negative integer cursor. */
function assertEventCursor(sessionId: string, afterSequence: number): void {
  const trimmed = sessionId.trim();
  if (trimmed.length === 0 || trimmed === EMPTY_UUID_D) {
    throw new OpenConnectError("invalid_request", "sessionId must be a non-empty session id.", {
      retryable: false,
    });
  }
  if (!Number.isInteger(afterSequence) || afterSequence < 0) {
    throw new OpenConnectError(
      "invalid_request",
      "afterSequence must be a non-negative integer.",
      { retryable: false },
    );
  }
}

function normalizeCloseEvent(ev: unknown): SessionCloseEvent {
  if (isRecord(ev)) {
    const rawCode = ev["code"];
    const code = typeof rawCode === "number" && Number.isInteger(rawCode) ? rawCode : 1005;
    const rawReason = typeof ev["reason"] === "string" ? ev["reason"] : "";
    const reason =
      rawReason.length > MAX_CLOSE_REASON_LENGTH
        ? rawReason.slice(0, MAX_CLOSE_REASON_LENGTH)
        : rawReason;
    const wasClean = typeof ev["wasClean"] === "boolean" ? ev["wasClean"] : code === 1000;
    return { code, reason, wasClean };
  }
  return { code: 1005, reason: "", wasClean: false };
}

/**
 * Fetch-based SDK for the OpenConnect v1 HTTP contract.
 * Speaks only HTTP/WebSocket; it never exposes NATS to consumers.
 */
export class OpenConnectClient {
  private readonly baseUrl: string;
  private readonly eventUrl?: string;
  private readonly token?: string;
  private readonly timeoutMs?: number;
  private readonly fetchImpl: FetchImpl;
  private readonly websocketImpl?: WebSocketFactory;
  private readonly defaultHeaders: Record<string, string>;

  constructor(options: OpenConnectClientOptions) {
    const rawUrl = options.baseUrl ?? options.apiBaseUrl;
    if (!rawUrl || rawUrl.trim().length === 0) {
      throw new OpenConnectError("invalid_request", "baseUrl (or apiBaseUrl) must not be empty.");
    }
    this.baseUrl = rawUrl.replace(/\/+$/, "");
    if (options.eventUrl !== undefined && options.eventUrl.trim().length > 0) {
      this.eventUrl = options.eventUrl.trim().replace(/\/+$/, "");
    }
    if (options.token !== undefined) this.token = options.token;
    if (options.timeoutMs !== undefined) {
      if (!Number.isFinite(options.timeoutMs) || options.timeoutMs <= 0) {
        throw new OpenConnectError("invalid_request", "timeoutMs must be a positive number.");
      }
      this.timeoutMs = options.timeoutMs;
    }
    const configuredFetch = options.fetchImpl ?? (globalThis.fetch as FetchImpl | undefined);
    if (configuredFetch === undefined) {
      throw new OpenConnectError(
        "invalid_request",
        "No fetch implementation available. Provide options.fetchImpl.",
      );
    }
    this.fetchImpl = configuredFetch.bind(globalThis);
    if (options.websocketImpl !== undefined) {
      this.websocketImpl = options.websocketImpl;
    } else {
      const Ws = (globalThis as Record<string, unknown>)["WebSocket"] as
        | (new (url: string, protocols?: string | string[]) => EventSocket)
        | undefined;
      if (Ws !== undefined) {
        this.websocketImpl = (url, protocols) => new Ws(url, protocols);
      }
    }
    this.defaultHeaders = { ...(options.defaultHeaders ?? {}) };
  }

  /** POST /tasks — accept a task. `idempotencyKey` defaults to `clientTaskId`. */
  async createTask(
    input: CreateTaskInput,
    idempotencyKey?: string,
    options?: RequestOptions,
  ): Promise<TaskRecord> {
    const legacy = input as CreateTaskInput & { input?: unknown; agentId?: unknown };
    if (legacy.input !== undefined || legacy.agentId !== undefined) {
      throw new OpenConnectError("invalid_request", "Use message instead of input; task submission does not select an agentId.");
    }
    const body: CreateTaskRequest = { clientTaskId: input.clientTaskId };
    if (input.message !== undefined) body.message = input.message;
    if (input.sessionId !== undefined) body.sessionId = input.sessionId;
    return this.request<TaskRecord>(
      "/tasks",
      {
        method: "POST",
        headers: { [IDEMPOTENCY_HEADER]: idempotencyKey ?? input.clientTaskId },
        body: JSON.stringify(body),
      },
      options,
    );
  }

  /** GET /tasks/{taskId} — fetch a task record. */
  async getTask(taskId: string, options?: RequestOptions): Promise<TaskRecord> {
    return this.request<TaskRecord>(`/tasks/${encodeURIComponent(taskId)}`, undefined, options);
  }

  /** POST /tasks/{taskId}/cancel — request task cancellation. */
  async cancelTask(taskId: string, options?: RequestOptions): Promise<TaskRecord> {
    return this.request<TaskRecord>(
      `/tasks/${encodeURIComponent(taskId)}/cancel`,
      { method: "POST" },
      options,
    );
  }

  /** GET /capabilities — list advertised capabilities. */
  async listCapabilities(options?: RequestOptions): Promise<Capability[]> {
    return this.request<Capability[]>("/capabilities", undefined, options);
  }

  /** Lists ready host capabilities across all registry kinds. */
  async listReadyHostCapabilities(options?: RequestOptions): Promise<ReadyHostCapability[]> {
    return this.request<ReadyHostCapability[]>("/capabilities/ready", undefined, options);
  }

  /** GET /sessions/{sessionId}/events?afterSequence=n — replay events. */
  async replayEvents(
    sessionId: string,
    afterSequence = 0,
    options?: RequestOptions,
  ): Promise<SessionEvent[]> {
    assertEventCursor(sessionId, afterSequence);
    const path =
      `/sessions/${encodeURIComponent(sessionId)}/events` +
      `?afterSequence=${encodeURIComponent(String(afterSequence))}`;
    return this.request<SessionEvent[]>(path, undefined, options);
  }

  /**
   * Subscribe to live session events over WebSocket.
   * When a bearer `token` is configured, obtains a short-lived single-use ticket via
   * `POST /sessions/{id}/events/ticket` so the long-lived token never appears in URLs.
   * Returns an unsubscribe function that closes the socket without triggering `onError`.
   */
  subscribeEvents(
    sessionId: string,
    handlers: {
      onEvent: (event: SessionEvent) => void;
      /** Called once with the server's `registered` control frame. Never delivered to onEvent. */
      onRegistered?: (registration: SessionRegistration) => void;
      onError?: (error: OpenConnectError) => void;
      /** Called on every WebSocket close with code, length-bounded reason, and clean flag. */
      onClose?: (event: SessionCloseEvent) => void;
      afterSequence?: number;
      signal?: AbortSignal;
    },
  ): () => void {
    const after = handlers.afterSequence ?? 0;
    assertEventCursor(sessionId, after);
    if (this.websocketImpl === undefined) {
      throw new OpenConnectError(
        "invalid_request",
        "No WebSocket implementation available. Provide options.websocketImpl.",
      );
    }
    if (handlers.signal?.aborted === true) {
      return () => {};
    }

    const rawWsBase = (this.eventUrl ?? this.baseUrl).replace(/^http/, "ws").replace(/\/+$/, "");
    const baseWithoutEvents = rawWsBase.endsWith("/events")
      ? rawWsBase.slice(0, -"/events".length)
      : rawWsBase;
    const baseStreamUrl =
      `${baseWithoutEvents}/sessions/${encodeURIComponent(sessionId)}/events` +
      `?afterSequence=${encodeURIComponent(String(after))}`;

    let closedByClient = false;
    let socket: EventSocket | undefined;
    const ticketAbort = this.token !== undefined ? new AbortController() : undefined;

    const onAbort = (): void => {
      unsubscribe();
    };
    if (handlers.signal !== undefined) {
      handlers.signal.addEventListener("abort", onAbort, { once: true });
    }

    const cleanupSignal = (): void => {
      if (handlers.signal !== undefined) {
        handlers.signal.removeEventListener("abort", onAbort);
      }
    };

    const unsubscribe = (): void => {
      if (closedByClient) return;
      closedByClient = true;
      cleanupSignal();
      ticketAbort?.abort();
      socket?.close();
    };

    const attachSocket = (url: string): void => {
      if (closedByClient || this.websocketImpl === undefined) return;
      socket = this.websocketImpl(url, "openconnect.v1");
      const onMessage = (ev: unknown): void => {
        try {
          const raw =
            typeof ev === "object" && ev !== null && "data" in ev
              ? String((ev as { data: unknown }).data)
              : String(ev);
          const frame: unknown = JSON.parse(raw);
          if (isRegisteredFrame(frame)) {
            if (typeof frame["connectionId"] !== "string" || typeof frame["sessionId"] !== "string") {
              throw new OpenConnectError("invalid_request", "Malformed registered frame.");
            }
            handlers.onRegistered?.({
              connectionId: frame["connectionId"],
              sessionId: frame["sessionId"],
            });
          } else if (isSessionEventShape(frame)) {
            handlers.onEvent(frame as unknown as SessionEvent);
          } else {
            throw new OpenConnectError("invalid_request", "Unexpected frame on session event stream.");
          }
        } catch (error) {
          handlers.onError?.(
            error instanceof OpenConnectError
              ? error
              : new OpenConnectError("invalid_request", "Failed to parse session event."),
          );
        }
      };
      const onError = (): void => {
        if (closedByClient) return;
        const code: OpenConnectErrorCode =
          this.token === undefined ? "unauthorized" : "invalid_request";
        const message =
          this.token === undefined
            ? "Session event stream error; credentials may be missing or rejected."
            : "Session event stream error.";
        handlers.onError?.(new OpenConnectError(code, message));
      };
      const onClose = (ev: unknown): void => {
        cleanupSignal();
        const closeEvent = normalizeCloseEvent(ev);
        handlers.onClose?.(closeEvent);
        if (closedByClient || closeEvent.code === 1000) return;
        const isAuthClose = closeEvent.code === 1008;
        const errorCode: OpenConnectErrorCode = isAuthClose ? "unauthorized" : "stream_closed";
        const message =
          closeEvent.reason.length > 0
            ? closeEvent.reason
            : `Session event stream closed with code ${String(closeEvent.code)}.`;
        handlers.onError?.(
          new OpenConnectError(errorCode, message, {
            closeCode: closeEvent.code,
            retryable: !isAuthClose,
          }),
        );
      };
      socket.addEventListener("message", onMessage);
      socket.addEventListener("error", onError);
      socket.addEventListener("close", onClose);
    };

    if (this.token !== undefined) {
      const ticketPath = `/sessions/${encodeURIComponent(sessionId)}/events/ticket`;
      void this.request<SessionEventTicket>(
        ticketPath,
        { method: "POST" },
        ticketAbort === undefined ? undefined : { signal: ticketAbort.signal },
      )
        .then((ticketResponse) => {
          if (closedByClient) return;
          if (
            !isRecord(ticketResponse) ||
            typeof ticketResponse["ticket"] !== "string" ||
            !TICKET_RE.test(ticketResponse["ticket"]) ||
            typeof ticketResponse["expiresAt"] !== "string" ||
            !(Date.parse(ticketResponse["expiresAt"]) > Date.now())
          ) {
            handlers.onError?.(
              new OpenConnectError("unauthorized", "Session event ticket response was invalid or expired."),
            );
            return;
          }
          const streamUrl =
            `${baseWithoutEvents}/sessions/${encodeURIComponent(sessionId)}/events/stream` +
            `?afterSequence=${encodeURIComponent(String(after))}` +
            `&ticket=${encodeURIComponent(ticketResponse["ticket"])}`;
          attachSocket(streamUrl);
        })
        .catch((error: unknown) => {
          if (closedByClient) return;
          cleanupSignal();
          handlers.onError?.(
            error instanceof OpenConnectError
              ? error
              : new OpenConnectError("unauthorized", "Failed to obtain session event ticket."),
          );
        });
    } else {
      attachSocket(baseStreamUrl);
    }

    return unsubscribe;
  }

  private async request<T>(
    path: string,
    init?: RequestInit,
    requestOptions?: RequestOptions,
  ): Promise<T> {
    const userSignal = requestOptions?.signal;
    if (userSignal?.aborted === true) {
      throw new OpenConnectError("request_aborted", "Request was aborted.", { retryable: false });
    }

    const headers: Record<string, string> = {
      Accept: "application/json",
      ...this.defaultHeaders,
      ...(init?.headers as Record<string, string> | undefined),
    };
    if (init?.body !== undefined) headers["Content-Type"] = "application/json";
    if (this.token !== undefined) headers["Authorization"] = `Bearer ${this.token}`;

    const needsController = userSignal !== undefined || this.timeoutMs !== undefined;
    let controller: AbortController | undefined;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let timedOut = false;
    let userAborted = false;
    let onUserAbort: (() => void) | undefined;

    if (needsController) {
      controller = new AbortController();
      if (userSignal !== undefined) {
        onUserAbort = () => {
          userAborted = true;
          controller?.abort();
        };
        userSignal.addEventListener("abort", onUserAbort, { once: true });
      }
      if (this.timeoutMs !== undefined) {
        timer = setTimeout(() => {
          timedOut = true;
          controller?.abort();
        }, this.timeoutMs);
      }
    }

    const fetchInit: RequestInit =
      controller !== undefined
        ? { ...init, headers, signal: controller.signal }
        : { ...init, headers };

    try {
      let response: Response;
      try {
        response = await this.fetchImpl(`${this.baseUrl}${path}`, fetchInit);
      } catch {
        if (timedOut) {
          throw new OpenConnectError("request_timeout", "Request timed out.", { retryable: true });
        }
        if (userAborted) {
          throw new OpenConnectError("request_aborted", "Request was aborted.", {
            retryable: false,
          });
        }
        throw new OpenConnectError("invalid_request", "Network request failed.", {
          retryable: true,
        });
      }
      if (!response.ok) {
        throw await this.toError(response, path);
      }
      if (response.status === 204) return undefined as T;
      try {
        return (await response.json()) as T;
      } catch (error) {
        if (timedOut) {
          throw new OpenConnectError("request_timeout", "Request timed out.", { retryable: true });
        }
        if (userAborted) {
          throw new OpenConnectError("request_aborted", "Request was aborted.", {
            retryable: false,
          });
        }
        if (error instanceof Error && error.name === "AbortError") {
          throw new OpenConnectError("invalid_request", "Network request failed.", {
            retryable: true,
          });
        }
        throw new OpenConnectError(
          "invalid_request",
          "Response body was not valid JSON.",
          { status: response.status, retryable: false },
        );
      }
    } finally {
      if (timer !== undefined) clearTimeout(timer);
      if (userSignal !== undefined && onUserAbort !== undefined) {
        userSignal.removeEventListener("abort", onUserAbort);
      }
    }
  }

  private async toError(response: Response, path?: string): Promise<OpenConnectError> {
    let code: string | undefined;
    let bodyType: string | undefined;
    let message = `Request failed with status ${String(response.status)}.`;
    let correlationId: string | undefined;
    try {
      const body = (await response.json()) as Partial<{
        code: string;
        type: string;
        message: string;
        title: string;
        correlationId: string;
      }>;
      if (typeof body.code === "string") code = body.code;
      if (typeof body.type === "string") bodyType = body.type;
      if (typeof body.message === "string" && body.message.length > 0) {
        message = body.message;
      } else if (typeof body.title === "string" && body.title.length > 0) {
        message = body.title;
      }
      if (typeof body.correlationId === "string") correlationId = body.correlationId;
    } catch {
      // Non-JSON error body: fall back to status-based mapping.
    }
    return new OpenConnectError(statusToCode(response.status, code, { path, bodyType }), message, {
      status: response.status,
      ...(correlationId === undefined ? {} : { correlationId }),
      retryable: response.status === 429 || response.status >= 500,
    });
  }
}

/**
 * Creates an OpenConnectClient instance from configuration options.
 * Conforms to openconnect-registration-spec §3.5.
 */
export function createOpenConnectClient(options: OpenConnectClientOptions): OpenConnectClient {
  return new OpenConnectClient(options);
}
