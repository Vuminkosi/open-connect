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

Errors are thrown as `OpenConnectError` with kebab-case `code`
(`task_not_found`, `unauthorized`, `conflict`, `rate_limited`, …),
numeric `status`, and `retryable` for 429/5xx.
