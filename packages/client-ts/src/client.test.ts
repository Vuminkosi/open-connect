import { describe, expect, it, vi } from "vitest";
import { readFileSync } from "node:fs";
import { OpenConnectClient, OpenConnectError } from "./client.js";
import type { CreateTaskInput } from "./client.js";
import type { Capability, SessionEvent, TaskRecord } from "./types.js";

const SESSION_ID = "123e4567-e89b-12d3-a456-426614174000";
const TASK_ULID = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
const TENANT_ULID = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
const PRINCIPAL_ULID = "01ARZ3NDEKTSV4RRFFQ69G5FAX";

function jsonResponse(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json" },
  });
}

function clientWith(fetchImpl: (input: string | URL, init?: RequestInit) => Promise<Response>) {
  return new OpenConnectClient({ baseUrl: "https://api.example.test/openconnect/v1", fetchImpl });
}

describe("createTask", () => {
  it("posts the host task request and returns its ULID record", async () => {
    const record = JSON.parse(readFileSync(new URL("../tests/fixtures/task-record.json", import.meta.url), "utf8")) as TaskRecord;
    const fetchImpl = vi.fn(async () =>
      jsonResponse(202, record),
    );
    const client = clientWith(fetchImpl);
    const task = await client.createTask(
      { clientTaskId: "client-1", sessionId: TASK_ULID, message: "hello" },
      "idem-1",
    );
    expect(task).toEqual(record);
    expect(fetchImpl).toHaveBeenCalledTimes(1);
    const call = fetchImpl.mock.calls[0] as unknown as [string, RequestInit];
    const [url, init] = call;
    expect(url).toBe("https://api.example.test/openconnect/v1/tasks");
    expect(init.method).toBe("POST");
    expect((init.headers as Record<string, string>)["Idempotency-Key"]).toBe("idem-1");
    expect(JSON.parse(String(init.body))).toEqual({ clientTaskId: "client-1", sessionId: TASK_ULID, message: "hello" });
  });

  it("rejects the obsolete input and agentId shape instead of dropping its prompt", async () => {
    const fetchImpl = vi.fn(async () => jsonResponse(202, {}));
    const legacy = { clientTaskId: "client-1", input: "hello", agentId: "agent-a" } as unknown as CreateTaskInput;
    await expect(clientWith(fetchImpl).createTask(legacy)).rejects.toMatchObject({ code: "invalid_request" });
    expect(fetchImpl).not.toHaveBeenCalled();
  });
});

describe("getTask", () => {
  it("returns the task record", async () => {
    const record: TaskRecord = { id: TASK_ULID, tenantId: TENANT_ULID, principalId: PRINCIPAL_ULID, state: "running" };
    const client = clientWith(vi.fn(async () => jsonResponse(200, record)));
    await expect(client.getTask(TASK_ULID)).resolves.toEqual(record);
  });

  it("maps 404 to task_not_found", async () => {
    const client = clientWith(
      vi.fn(async () => jsonResponse(404, { code: "task_not_found", message: "No such task." })),
    );
    const error = await client.getTask("missing").catch((e: unknown) => e);
    expect(error).toBeInstanceOf(OpenConnectError);
    expect((error as OpenConnectError).code).toBe("task_not_found");
    expect((error as OpenConnectError).status).toBe(404);
    expect((error as OpenConnectError).retryable).toBe(false);
  });
});

describe("cancelTask", () => {
  it("posts to the cancel endpoint", async () => {
    const fetchImpl = vi.fn(async () =>
      jsonResponse(200, { id: TASK_ULID, tenantId: TENANT_ULID, principalId: PRINCIPAL_ULID, state: "cancelled" }),
    );
    const client = clientWith(fetchImpl);
    const task = await client.cancelTask(TASK_ULID);
    expect(task.state).toBe("cancelled");
    const cancelCall = fetchImpl.mock.calls[0] as unknown as [string, RequestInit];
    const [url, init] = cancelCall;
    expect(url).toBe(`https://api.example.test/openconnect/v1/tasks/${TASK_ULID}/cancel`);
    expect(init.method).toBe("POST");
  });
});

describe("listCapabilities", () => {
  it("returns capabilities", async () => {
    const capabilities: Capability[] = [
      { schemaVersion: "openconnect.v1", id: "chat-1", kind: "chat", state: "ready", version: "1.0.0" },
    ];
    const client = clientWith(vi.fn(async () => jsonResponse(200, capabilities)));
    await expect(client.listCapabilities()).resolves.toEqual(capabilities);
  });
});

describe("listReadyHostCapabilities", () => {
  it("reads logical host capabilities in their actual registry shape", async () => {
    const capabilities = [
      { id: { value: "knowledge.embed" }, kind: "model", state: "ready" },
      { id: { value: "knowledge.index" }, kind: "tool", state: "ready" },
    ];
    const fetch = vi.fn(async () => jsonResponse(200, capabilities));
    const client = clientWith(fetch);
    await expect(client.listReadyHostCapabilities()).resolves.toEqual(capabilities);
    expect(fetch).toHaveBeenCalledWith("https://api.example.test/openconnect/v1/capabilities/ready", expect.anything());
  });
});

describe("replayEvents", () => {
  it("requests events after the cursor", async () => {
    const events: SessionEvent[] = [
      {
        schemaVersion: "openconnect.v1",
        eventId: "123e4567-e89b-12d3-a456-426614174002",
        eventType: "task.completed",
        sessionId: SESSION_ID,
        sequence: 1,
        occurredAt: "2026-01-01T00:00:00.000Z",
        payload: {},
      },
    ];
    const fetchImpl = vi.fn(async () => jsonResponse(200, events));
    const client = clientWith(fetchImpl);
    await expect(client.replayEvents(SESSION_ID, 0)).resolves.toEqual(events);
    const replayCall = fetchImpl.mock.calls[0] as unknown as [string, RequestInit?];
    const [url] = replayCall;
    expect(url).toBe(
      `https://api.example.test/openconnect/v1/sessions/${SESSION_ID}/events?afterSequence=0`,
    );
  });

  it("maps 401 to unauthorized", async () => {
    const client = clientWith(
      vi.fn(async () => jsonResponse(401, { code: "unauthorized", message: "Auth required." })),
    );
    const error = await client.replayEvents(SESSION_ID).catch((e: unknown) => e);
    expect((error as OpenConnectError).code).toBe("unauthorized");
  });

  it("maps 422 legacy problem type to legacy_event_without_identity", async () => {
    const client = clientWith(
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({
              type: "https://openconnect.dev/problems/legacy-event-without-canonical-identity",
              title: "A stored event lacks genuine canonical identity and cannot be projected.",
              status: 422,
              correlationId: "corr-9",
            }),
            { status: 422, headers: { "Content-Type": "application/problem+json" } },
          ),
      ),
    );
    const error = (await client.replayEvents(SESSION_ID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error).toBeInstanceOf(OpenConnectError);
    expect(error.code).toBe("legacy_event_without_identity");
    expect(error.status).toBe(422);
    expect(error.retryable).toBe(false);
    expect(error.correlationId).toBe("corr-9");
  });

  it("maps 422 without a problem body to unprocessable_entity", async () => {
    const client = clientWith(
      vi.fn(async () => new Response("{not-json", { status: 422 })),
    );
    const error = (await client.replayEvents(SESSION_ID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error.code).toBe("unprocessable_entity");
    expect(error.status).toBe(422);
    expect(error.retryable).toBe(false);
  });

  it("maps 404 without a code on the events path to session_not_found", async () => {
    const client = clientWith(
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({
              type: "https://openconnect.dev/problems/session-not-found",
              title: "No such session.",
              status: 404,
            }),
            { status: 404, headers: { "Content-Type": "application/problem+json" } },
          ),
      ),
    );
    const error = (await client.replayEvents(SESSION_ID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error.code).toBe("session_not_found");
    expect(error.status).toBe(404);
    expect(error.retryable).toBe(false);
  });

  it.each([-1, 1.5, Number.NaN])(
    "rejects invalid afterSequence %s before fetch",
    async (afterSequence) => {
      const fetchImpl = vi.fn(async () => jsonResponse(200, []));
      const client = clientWith(fetchImpl);
      const error = (await client
        .replayEvents(SESSION_ID, afterSequence)
        .catch((e: unknown) => e)) as OpenConnectError;
      expect(error).toBeInstanceOf(OpenConnectError);
      expect(error.code).toBe("invalid_request");
      expect(fetchImpl).not.toHaveBeenCalled();
    },
  );

  it.each(["", "   ", "00000000-0000-0000-0000-000000000000"])(
    "rejects empty session id %s before fetch",
    async (sessionId) => {
      const fetchImpl = vi.fn(async () => jsonResponse(200, []));
      const client = clientWith(fetchImpl);
      const error = (await client.replayEvents(sessionId).catch((e: unknown) => e)) as OpenConnectError;
      expect(error).toBeInstanceOf(OpenConnectError);
      expect(error.code).toBe("invalid_request");
      expect(fetchImpl).not.toHaveBeenCalled();
    },
  );
});

describe("subscribeEvents validation", () => {
  it("rejects negative cursor before opening a socket", () => {
    const openSocket = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: async () => jsonResponse(200, []),
      websocketImpl: openSocket,
    });
    let error: unknown;
    try {
      client.subscribeEvents(SESSION_ID, { onEvent: () => {}, afterSequence: -1 });
    } catch (e: unknown) {
      error = e;
    }
    expect(error).toBeInstanceOf(OpenConnectError);
    expect((error as OpenConnectError).code).toBe("invalid_request");
    expect(openSocket).not.toHaveBeenCalled();
  });

  it("rejects empty session id before opening a socket", () => {
    const openSocket = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: async () => jsonResponse(200, []),
      websocketImpl: openSocket,
    });
    let error: unknown;
    try {
      client.subscribeEvents("", { onEvent: () => {} });
    } catch (e: unknown) {
      error = e;
    }
    expect(error).toBeInstanceOf(OpenConnectError);
    expect((error as OpenConnectError).code).toBe("invalid_request");
    expect(openSocket).not.toHaveBeenCalled();
  });
});

describe("subscribeEvents frames", () => {
  const validEvent = {
    schemaVersion: "1.0",
    eventId: "evt-1",
    eventType: "task.completed",
    sessionId: SESSION_ID,
    sequence: 3,
    occurredAt: "2025-01-01T00:00:00Z",
    payload: {},
  };

  function subscribe(handlers: {
    onRegistered?: (r: { connectionId: string; sessionId: string }) => void;
    onEvent?: (e: SessionEvent) => void;
    onError?: (e: OpenConnectError) => void;
  }) {
    let listener: (ev: unknown) => void = () => {};
    const socket = {
      addEventListener: (type: string, l: (ev: unknown) => void) => {
        if (type === "message") listener = l;
      },
      close: () => {},
    };
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: vi.fn(),
      websocketImpl: () => socket,
    });
    const onEvent = handlers.onEvent ?? vi.fn();
    client.subscribeEvents(SESSION_ID, { ...handlers, onEvent });
    return { send: (data: unknown) => listener({ data: typeof data === "string" ? data : JSON.stringify(data) }), onEvent };
  }

  it("delivers legacy EventRecord frames from ULID session routes to onEvent", () => {
    const onError = vi.fn();
    const { send, onEvent } = subscribe({ onError });
    const legacy = { sessionId: "01ARZ3NDEKTSV4RRFFQ69G5FAV", sequence: 4, type: "task.completed", data: "{\"ok\":true}" };
    send({ type: "registered", connectionId: "c", sessionId: legacy.sessionId });
    send(legacy);
    expect(onEvent).toHaveBeenCalledTimes(1);
    expect(onEvent).toHaveBeenCalledWith(legacy);
    expect(onError).not.toHaveBeenCalled();
  });

  it("routes the registered frame to onRegistered only", () => {
    const onRegistered = vi.fn();
    const onError = vi.fn();
    const { send, onEvent } = subscribe({ onRegistered, onError });
    send({ type: "registered", connectionId: "conn-1", sessionId: SESSION_ID });
    expect(onRegistered).toHaveBeenCalledWith({ connectionId: "conn-1", sessionId: SESSION_ID });
    expect(onEvent).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();
  });

  it("silently consumes registered frames without an onRegistered handler", () => {
    const onError = vi.fn();
    const { send, onEvent } = subscribe({ onError });
    send({ type: "registered", connectionId: "conn-1", sessionId: SESSION_ID });
    expect(onEvent).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();
  });

  it("reports a registered frame with missing ids via onError", () => {
    const onRegistered = vi.fn();
    const onError = vi.fn();
    const { send, onEvent } = subscribe({ onRegistered, onError });
    send({ type: "registered", connectionId: 5 });
    expect(onRegistered).not.toHaveBeenCalled();
    expect(onEvent).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledTimes(1);
    expect(onError.mock.calls[0]?.[0]).toMatchObject({ code: "invalid_request" });
  });

  it("delivers valid session events to onEvent", () => {
    const onRegistered = vi.fn();
    const { send, onEvent } = subscribe({ onRegistered });
    send(validEvent);
    expect(onEvent).toHaveBeenCalledWith(validEvent);
    expect(onRegistered).not.toHaveBeenCalled();
  });

  it.each([
    ["malformed JSON", "{not json"],
    ["non-object", "42"],
    ["null", "null"],
    ["array", "[]"],
    ["unknown control frame", { type: "other", secret: "s3cret" }],
    ["missing eventId", { ...validEvent, eventId: undefined }],
    ["fractional sequence", { ...validEvent, sequence: 1.5 }],
    ["non-object payload", { ...validEvent, payload: "x" }],
  ])("reports %s via onError without calling onEvent", (_name, frame) => {
    const onError = vi.fn();
    const { send, onEvent } = subscribe({ onError });
    send(frame);
    expect(onEvent).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledTimes(1);
    const error = onError.mock.calls[0]?.[0] as OpenConnectError;
    expect(error.code).toBe("invalid_request");
    expect(error.message).not.toContain("s3cret");
  });

  it("keeps reporting handler exceptions through onError", () => {
    const onError = vi.fn();
    const { send } = subscribe({
      onEvent: () => {
        throw new Error("boom");
      },
      onError,
    });
    send(validEvent);
    expect(onError).toHaveBeenCalledTimes(1);
  });
});

describe("successful response body handling", () => {
  it.each([
    ["empty", ""],
    ["HTML", "<html>secret-body-text</html>"],
    ["truncated JSON", '{"id":"secret-body-text'],
  ])("wraps an unparsable 200 %s body in OpenConnectError", async (_name, body) => {
    const client = clientWith(async () => new Response(body, { status: 200 }));
    const error = await client.getTask(TASK_ULID).then(
      () => undefined,
      (e: unknown) => e,
    );
    expect(error).toBeInstanceOf(OpenConnectError);
    const typed = error as OpenConnectError;
    expect(typed.status).toBe(200);
    expect(typed.code).toBe("invalid_request");
    expect(typed.retryable).toBe(false);
    expect(typed.message).not.toContain("secret-body-text");
    expect(typed.message).not.toContain("html");
  });

  it("returns undefined for 204", async () => {
    const client = clientWith(async () => new Response(null, { status: 204 }));
    await expect(client.getTask(TASK_ULID)).resolves.toBeUndefined();
  });

  it("returns valid JSON unchanged", async () => {
    const client = clientWith(async () => jsonResponse(200, [{ a: 1 }]));
    await expect(client.listCapabilities()).resolves.toEqual([{ a: 1 }]);
  });

  it("maps AbortError during response body consumption to retryable OpenConnectError", async () => {
    const abortError = new Error("aborted while reading body");
    abortError.name = "AbortError";
    const client = clientWith(async () => ({
      ok: true,
      status: 200,
      json: async () => {
        throw abortError;
      },
    } as unknown as Response));

    const error = await client.getTask(TASK_ULID).then(
      () => undefined,
      (e: unknown) => e,
    );
    expect(error).toBeInstanceOf(OpenConnectError);
    const typed = error as OpenConnectError;
    expect(typed.code).toBe("invalid_request");
    expect(typed.message).toBe("Network request failed.");
    expect(typed.retryable).toBe(true);
  });
});

describe("HTTP error code mapping (#71)", () => {
  it.each([
    [400, "invalid_request", false],
    [401, "unauthorized", false],
    [403, "forbidden", false],
    [404, "task_not_found", false],
    [409, "conflict", false],
    [422, "unprocessable_entity", false],
    [429, "rate_limited", true],
    [500, "invalid_request", true],
    [503, "capability_unavailable", true],
  ] as const)("maps status %i without body code to %s (retryable=%s)", async (status, expectedCode, retryable) => {
    const client = clientWith(
      async () =>
        new Response(JSON.stringify({ type: "about:blank", title: "Error", status }), {
          status,
          headers: { "Content-Type": "application/problem+json" },
        }),
    );
    const error = (await client.getTask(TASK_ULID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error).toBeInstanceOf(OpenConnectError);
    expect(error.code).toBe(expectedCode);
    expect(error.status).toBe(status);
    expect(error.retryable).toBe(retryable);
  });

  it("maps non-JSON 403 body to forbidden", async () => {
    const client = clientWith(async () => new Response("Forbidden", { status: 403 }));
    const error = (await client.getTask(TASK_ULID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error.code).toBe("forbidden");
    expect(error.status).toBe(403);
    expect(error.retryable).toBe(false);
  });

  it.each([
    "unauthorized",
    "forbidden",
    "privacy_blocked",
    "tool_not_allowed",
    "approval_required",
    "capability_unavailable",
    "session_not_found",
    "task_not_found",
    "conflict",
    "rate_limited",
  ] as const)("preserves machine-readable server code %s", async (serverCode) => {
    const client = clientWith(
      async () =>
        new Response(JSON.stringify({ type: "about:blank", title: "Denied", status: 403, code: serverCode }), {
          status: 403,
          headers: { "Content-Type": "application/problem+json" },
        }),
    );
    const error = (await client.getTask(TASK_ULID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error.code).toBe(serverCode);
  });
});

describe("subscribeEvents close handling & ticket auth (#70, #215)", () => {
  function makeFakeSocket() {
    const listeners: Record<string, Array<(ev: unknown) => void>> = { message: [], error: [], close: [] };
    let closed = false;
    const socket = {
      addEventListener: (type: "message" | "error" | "close", l: (ev: unknown) => void) => {
        listeners[type]?.push(l);
      },
      close: vi.fn(() => {
        closed = true;
      }),
    };
    return {
      socket,
      isClosed: () => closed,
      emit: (type: "message" | "error" | "close", ev: unknown) => {
        for (const l of listeners[type] ?? []) l(ev);
      },
    };
  }

  it("delivers normal close (1000) to onClose without calling onError", () => {
    const fake = makeFakeSocket();
    const onClose = vi.fn();
    const onError = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: vi.fn(),
      websocketImpl: () => fake.socket,
    });
    client.subscribeEvents(SESSION_ID, { onEvent: () => {}, onClose, onError });
    fake.emit("close", { code: 1000, reason: "normal", wasClean: true });
    expect(onClose).toHaveBeenCalledWith({ code: 1000, reason: "normal", wasClean: true });
    expect(onError).not.toHaveBeenCalled();
  });

  it("reports code 1008 close via onClose and onError as unauthorized with closeCode", () => {
    const fake = makeFakeSocket();
    const onClose = vi.fn();
    const onError = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: vi.fn(),
      websocketImpl: () => fake.socket,
    });
    client.subscribeEvents(SESSION_ID, { onEvent: () => {}, onClose, onError });
    const longReason = "r".repeat(200);
    fake.emit("close", { code: 1008, reason: longReason, wasClean: false });
    expect(onClose).toHaveBeenCalledWith({
      code: 1008,
      reason: "r".repeat(123),
      wasClean: false,
    });
    expect(onError).toHaveBeenCalledTimes(1);
    const err = onError.mock.calls[0]?.[0] as OpenConnectError;
    expect(err.code).toBe("unauthorized");
    expect(err.closeCode).toBe(1008);
    expect(err.retryable).toBe(false);
  });

  it("does not call onError when client unsubscribes", () => {
    const fake = makeFakeSocket();
    const onClose = vi.fn();
    const onError = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: vi.fn(),
      websocketImpl: () => fake.socket,
    });
    const unsubscribe = client.subscribeEvents(SESSION_ID, { onEvent: () => {}, onClose, onError });
    unsubscribe();
    fake.emit("close", { code: 1006, reason: "", wasClean: false });
    expect(fake.socket.close).toHaveBeenCalledTimes(1);
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(onError).not.toHaveBeenCalled();
  });

  it("reports unauthorized on stream error when no token is configured", () => {
    const fake = makeFakeSocket();
    const onError = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: vi.fn(),
      websocketImpl: () => fake.socket,
    });
    client.subscribeEvents(SESSION_ID, { onEvent: () => {}, onError });
    fake.emit("error", {});
    expect(onError).toHaveBeenCalledTimes(1);
    expect((onError.mock.calls[0]?.[0] as OpenConnectError).code).toBe("unauthorized");
  });

  it("exchanges bearer token for a single-use ticket and never puts token in WebSocket URL", async () => {
    const fake = makeFakeSocket();
    const openedUrls: string[] = [];
    const secretToken = "super-secret-bearer-token-value";
    const fetchImpl = vi.fn(async (input: string | URL, init?: RequestInit) => {
      expect(String(input)).toBe(
        `https://api.example.test/openconnect/v1/sessions/${SESSION_ID}/events/ticket`,
      );
      expect(init?.method).toBe("POST");
      expect((init?.headers as Record<string, string>)["Authorization"]).toBe(`Bearer ${secretToken}`);
      return jsonResponse(201, {
        ticket: "ws_ticket_12345",
        expiresAt: new Date(Date.now() + 30_000).toISOString(),
      });
    });
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      token: secretToken,
      fetchImpl,
      websocketImpl: (url) => {
        openedUrls.push(url);
        return fake.socket;
      },
    });
    const onError = vi.fn();
    client.subscribeEvents(SESSION_ID, { onEvent: () => {}, onError });
    await vi.waitFor(() => {
      expect(openedUrls).toHaveLength(1);
    });
    expect(openedUrls[0]).toContain("ticket=ws_ticket_12345");
    expect(openedUrls[0]).not.toContain(secretToken);
    expect(onError).not.toHaveBeenCalled();
  });
});

describe("AbortSignal and timeoutMs (#217)", () => {
  it("rejects immediately with request_aborted when signal is already aborted", async () => {
    const fetchImpl = vi.fn(async () => jsonResponse(200, []));
    const client = clientWith(fetchImpl);
    const ac = new AbortController();
    ac.abort();
    const error = (await client
      .listCapabilities({ signal: ac.signal })
      .catch((e: unknown) => e)) as OpenConnectError;
    expect(error).toBeInstanceOf(OpenConnectError);
    expect(error.code).toBe("request_aborted");
    expect(error.retryable).toBe(false);
    expect(fetchImpl).not.toHaveBeenCalled();
  });

  it("passes AbortSignal to fetch and rejects mid-flight abort with request_aborted", async () => {
    let receivedSignal: AbortSignal | null | undefined;
    const fetchImpl = vi.fn(
      (_input: string | URL, init?: RequestInit) =>
        new Promise<Response>((_resolve, reject) => {
          receivedSignal = init?.signal;
          init?.signal?.addEventListener("abort", () => {
            const err = new Error("Aborted");
            err.name = "AbortError";
            reject(err);
          });
        }),
    );
    const client = clientWith(fetchImpl);
    const ac = new AbortController();
    const pending = client.getTask(TASK_ULID, { signal: ac.signal });
    ac.abort();
    const error = (await pending.catch((e: unknown) => e)) as OpenConnectError;
    expect(receivedSignal?.aborted).toBe(true);
    expect(error.code).toBe("request_aborted");
    expect(error.retryable).toBe(false);
  });

  it("rejects with retryable request_timeout when timeoutMs elapses", async () => {
    const fetchImpl = vi.fn(
      (_input: string | URL, init?: RequestInit) =>
        new Promise<Response>((_resolve, reject) => {
          init?.signal?.addEventListener("abort", () => {
            const err = new Error("Timed out");
            err.name = "AbortError";
            reject(err);
          });
        }),
    );
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      timeoutMs: 25,
      fetchImpl,
    });
    const error = (await client.getTask(TASK_ULID).catch((e: unknown) => e)) as OpenConnectError;
    expect(error).toBeInstanceOf(OpenConnectError);
    expect(error.code).toBe("request_timeout");
    expect(error.retryable).toBe(true);
  });

  it("closes subscribeEvents socket on signal abort without calling onError", () => {
    const close = vi.fn();
    const socket = { addEventListener: vi.fn(), close };
    const onError = vi.fn();
    const client = new OpenConnectClient({
      baseUrl: "https://api.example.test/openconnect/v1",
      fetchImpl: vi.fn(),
      websocketImpl: () => socket,
    });
    const ac = new AbortController();
    client.subscribeEvents(SESSION_ID, { onEvent: () => {}, onError, signal: ac.signal });
    ac.abort();
    expect(close).toHaveBeenCalledTimes(1);
    expect(onError).not.toHaveBeenCalled();
  });
});

