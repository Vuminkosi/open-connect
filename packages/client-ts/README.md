# @openconnect/client

Fetch-based TypeScript SDK for the OpenConnect v1 HTTP contract
(`contracts/openapi/openconnect.v1.yaml`). Browser + Node 24, ESM with types.
Speaks only HTTP/WebSocket — it never exposes NATS to consumers.

## Install

> **Not yet published to npm:** `@openconnect/*` packages are currently
> source-only and are not yet published to the public npm registry (`npmjs.org`
> returns 404). Consume them from a local checkout of this repository via
> `file:` dependencies or locally packed tarballs.

- **Runtime:** Node.js `>=24` (or any modern ESM browser bundler).
- **Peer dependencies:** none.

Build and pack from this repository:

```bash
npm --prefix packages/client-ts ci
npm --prefix packages/client-ts run build
npm --prefix packages/client-ts pack
```

Or reference directly from another local project's `package.json`:

```json
{
  "dependencies": {
    "@openconnect/client": "file:../open-connect/packages/client-ts"
  }
}
```

## Usage

```ts
import { OpenConnectClient } from "@openconnect/client";

const client = new OpenConnectClient({
  baseUrl: "https://host/openconnect/v1",
  token: process.env["OPENCONNECT_TOKEN"],
});

const task = await client.createTask(
  { clientTaskId: "client-1", sessionId: "<session-ulid>", message: "hello" },
  "idempotency-key-1",
);
const current = await client.getTask(task.id);
const hostCapabilities = await client.listReadyHostCapabilities();
const events = await client.replayEvents("<session-ulid>", 0);
const unsubscribe = client.subscribeEvents("<session-ulid>", { onEvent: console.log });
unsubscribe();
```

After the stream connects, the host sends a `registered` control frame
(`{"type":"registered","connectionId":"...","sessionId":"..."}`). `subscribeEvents`
no longer passes this frame to `onEvent`; supply the optional `onRegistered`
callback to receive it as a `SessionRegistration` (`connectionId`, `sessionId`).
Without the callback the frame is ignored. Frames that are neither a valid
`registered` frame nor a well-formed event are reported to `onError` as
`invalid_request` and are not delivered to `onEvent`. Callers that previously
filtered `type === "registered"` inside `onEvent` can remove that check.

UUID session routes deliver canonical `SessionEvent` frames. ULID session routes
deliver the legacy host record (`sessionId`, `sequence`, `type`, `data`), which is
passed to `onEvent` unchanged as before. Unlike the .NET client, which skips records
it cannot deserialize, the TypeScript client reports unrecognized frames to `onError`.

```ts
const controller = new AbortController();
client.subscribeEvents("<session-ulid>", {
  onRegistered: ({ connectionId }) => console.log("connected", connectionId),
  onEvent: console.log,
  onClose: ({ code, reason, wasClean }) => console.log("closed", code, reason, wasClean),
  onError: console.error,
  signal: controller.signal,
});
```

### Live stream authentication & termination

- **Bearer-token auth:** When `token` is configured on `OpenConnectClient`, `subscribeEvents`
  exchanges it for a short-lived single-use ticket via `POST /sessions/{id}/events/ticket`
  and connects with `?ticket=<ticket>` so long-lived bearer tokens never appear in WebSocket URLs.
  When `token` is omitted (e.g. cookie-authenticated browser sessions), the socket opens directly.
- **Close semantics:** Every WebSocket `close` event is delivered to `onClose` with
  `{ code, reason, wasClean }` (with `reason` bounded to 123 characters). Non-normal server
  closes (`code !== 1000`) also invoke `onError` with an `OpenConnectError` exposing `closeCode`
  (`code: "unauthorized"` for policy violation `1008`, `code: "stream_closed"` otherwise).
  Calling the returned `unsubscribe()` function or aborting `signal` closes the stream without
  triggering `onError`.

### Cancellation & timeouts

All HTTP methods accept an optional trailing `{ signal?: AbortSignal }` argument, and
`OpenConnectClientOptions.timeoutMs` sets a default per-request deadline:

```ts
const client = new OpenConnectClient({
  baseUrl: "https://host/openconnect/v1",
  timeoutMs: 10_000,
});
const ac = new AbortController();
const task = await client.getTask("<task-ulid>", { signal: ac.signal });
```

Aborting a signal rejects with `OpenConnectError` (`code: "request_aborted"`, `retryable: false`).
Exceeding `timeoutMs` rejects with `OpenConnectError` (`code: "request_timeout"`, `retryable: true`).

## Messaging realtime

`createMessagingRealtimeSession` requests a single-use WebSocket ticket for each connection and replays events from the last accepted cursor. Supply a current profile-epoch check and either an authenticated cookie session or a callback that returns the current bearer token. Store `currentCursor` with the corresponding profile if replay must resume after an application restart.

```ts
import { createMessagingRealtimeSession } from "@openconnect/client";

const realtime = createMessagingRealtimeSession({
  gatewayUrl: "https://gateway.example/",
  profileId: "<profile-id>",
  profileEpoch: 1,
  isCurrentEpoch: (epoch, profileId) => epoch === 1 && profileId === "<profile-id>",
  getBearerToken: async () => getCurrentAccessToken(),
  onEvent: event => applyMessagingEvent(event),
});
await realtime.connect();
// Dispose when the profile is deactivated.
realtime.dispose();
```

The host must enable messaging, authorize the profile and device, and configure durable replay with stable signing keys. Live delivery is ephemeral; retain and resume the replay cursor for recovery.

`listReadyHostCapabilities()` reads the authenticated host registry across all
kinds. Descriptors contain the logical ID under `id.value` and include only ready,
non-expired registrations. Registration and worker readiness remain the host
application's responsibility. The existing `listCapabilities()` method is retained
for compatibility.

Task submission sends `clientTaskId`, optional `message`, and an optional existing
session ULID. Task records contain `id`, `tenantId`, `principalId`, and the host's
kebab-case lifecycle `state`; the IDs are canonical ULIDs. The former `input` and
`agentId` fields and `taskId` response member did not match the host. Migrate callers
to `message` and `id`; task submission does not currently select an agent by ID.

Errors are thrown as `OpenConnectError` with `snake_case` `code`
(`task_not_found`, `session_not_found`, `unauthorized`, `forbidden`, `privacy_blocked`,
`tool_not_allowed`, `approval_required`, `capability_unavailable`, `conflict`,
`rate_limited`, `request_aborted`, `request_timeout`, `stream_closed`, …),
numeric `status`, and `retryable` for 429/5xx/timeouts. Consumers with exhaustive
`switch` statements on `OpenConnectErrorCode` should include a `default` branch.
