# Changelog

## Unreleased

- **BREAKING CHANGE:** `GET /openconnect/v1/messaging/keys/packages` now requires an `IMessagingAuthorizer` allow decision (`MessagingPermission.Initiate`) to consume key packages owned by another principal or an agent, denies device-only lookups, and returns 429 with `Retry-After` past `MessagingHostingOptions.KeyPackageConsumeLimitPerCaller`/`KeyPackageConsumeLimitPerTarget`. Hosts that do not register an `IMessagingAuthorizer` continue to fail closed with 503. Responses carry `Cache-Control: no-store`, and an authorizer fault returns 503 without detail. See ADR-IMSG-004 (#167).

- Fixed secret restoration (#173): `StreamingPlaceholderBuffer` and `TokenRestorationService` now never restore secret-category tokens (`SECRET`, `CREDENTIAL`, `API_KEY`, `PRIVATE_KEY`, `ACCESS_TOKEN`, `PASSWORD`) and fail closed. Added `ISecretAwareTokenVault`, implemented by `TokenVault`. Custom or decorated `ITokenVault` implementations that do not implement it no longer have any token restored; implement `ISecretAwareTokenVault` to restore non-secret tokens again.

- Fixed Navigator `EgressGuard` (#135): it now denies IPv4 192.0.0.0/24, 192.0.2.0/24, 198.18.0.0/15, 198.51.100.0/24, 203.0.113.0/24, 192.88.99.0/24 and 240.0.0.0/4, and IPv6 NAT64 local-use, Teredo, documentation and IPv4-compatible ranges. IPv4 embedded in NAT64, SIIT (::ffff:0:0:0/96) and 6to4 addresses is evaluated with the IPv4 rules. Public API is unchanged.

- Fixed `OpenConnectClientException.ErrorCode` being null for host Problem Details (#110). When the body has no valid `code`, the SDK client now derives the code from the last path segment of an absolute `https` problem `type` URI (for example `https://openconnect.dev/problems/idempotency-conflict` gives `idempotency-conflict`). A body `code` still takes precedence. `type` values that are over 256 characters, relative, non-https, or that contain whitespace, control characters, userinfo, query or fragment yield null, as do segments that are not 1 to 64 ASCII letters, digits, `_` or `-`. `Message` remains fixed text and never includes the problem `title` or `detail`. Dot segments (`.`, `..`) and percent-escapes in the path yield null. Behavior change: callers that relied on a null `ErrorCode` for host 409 responses (idempotency conflict, session presence) now receive `idempotency-conflict` or `session-presence`.

- Worker capability descriptors registered by the `AddOpenConnect*Worker` helpers (#142) no longer expire one hour after startup. They use `DateTimeOffset.MaxValue` as a non-expiring registration, `WorkerCapabilityRegistry.UpdateReadiness` keeps non-expiring descriptors non-expiring and never shortens a finite expiry, and the mirrored `worker.*` entries in `ICapabilityRegistry` live as long as their descriptor and are marked stale when it lapses. `WorkerCapabilityRegistry` now uses the `TimeProvider` registered in DI. Hosts that relied on descriptors lapsing after one hour must register finite `ExpiresAt` values themselves.

- `POST /openconnect/v1/messaging/followups` (#165) now requires the caller to be an active human participant of the conversation (otherwise 404, nothing stored) and requires `IMessagingAuthorizer` approval of `MessagingPermission.FollowUp` for the agent id named in the request (otherwise 403). Hosts whose authorizer approved follow-ups without inspecting the target agent should validate it.

- `WorkerEventConsumer` now records a `(tenantId, eventId)` as processed only after the handler succeeds (#164), rejects null handlers and concurrent in-flight duplicates with `InvalidOperationException`, rejects conflicting payloads for the same event ID with `409 conflict`, and documents its process-local, bounded 1-hour retention deduplication scope; handlers must be idempotent.

- `PrivacyOptions.DefaultTokenTtl` is now applied to vault tokens created by the rules detector registered with `AddOpenConnectRulesDetector` (#153). Previously the detector always used 30 minutes. The default is still 30 minutes. `RulesSecurityDetector` now has an optional `tokenTtl` constructor parameter.

- The TypeScript client's `subscribeEvents` no longer delivers the server `registered` control frame to `onEvent`. It is exposed through the new optional `onRegistered` callback (`SessionRegistration`), and malformed or unrecognized frames are reported to `onError` instead of `onEvent` (#106). Both the canonical (UUID route) and legacy `EventRecord` (ULID route) event shapes are still delivered to `onEvent`. This differs from the .NET client, which silently skips undeserializable records.

- Fixed `NatsMessagingEventPublisher` deduplication (#172): the JetStream `Nats-Msg-Id` is now tenant-scoped (`{tenantId}:{eventId}`) so equal event ids from different tenants no longer suppress each other on a shared stream. A concurrent duplicate dispatch now waits for the in-flight publish and returns `false` only after it succeeded; if it failed, the duplicate publishes itself. Upgrade note: the broker dedup identity changed, so an event published by an older version within the stream duplicate window may be delivered once more if re-published after upgrade. Public signatures are unchanged.

- Fixed `InMemoryBudgetGuard.Settle` and `Release` (#99) to use the stored reservation's scope and amount instead of the caller-supplied `BudgetReservation`. A forged or inflated `Amount` or an unknown `ScopeKey` can no longer corrupt reserved/spent totals, throw `KeyNotFoundException`, or block the wrong scope under `MissingCostPolicy.Deny`. Calls with an unknown reservation Id remain idempotent no-ops. No public API shape change.

- OpenConnect Cloud options are no longer inert (#186). With the default `RequirePrivacyEgressApproval = true`, content-bearing Cloud calls now throw `OpenConnectCloudException` before any HTTP request unless an `IOpenConnectCloudEgressApproval` is registered (`AddOpenConnectCloudEgressApproval`); set the option to `false` to opt out. `CloudAuthenticationMode.WorkloadCredential` now sends a bearer token from the new `IOpenConnectCloudCredentialProvider` (`AddOpenConnectCloudWorkloadCredential`) and fails at startup or client construction when none is registered. `OpenConnectCloudOptions.Routing` is marked `[Obsolete]` and remains reserved with no effect. Existing callers of text-bearing Cloud methods must register an approval or opt out.

- Messaging attachment routes (#166) now fail closed with 503 when `IMessagingConversationStore` is not registered (previously the membership check was skipped), and `complete` re-checks that the initiator is still an active conversation participant. Hosts that wire an attachment store without a conversation store must register one. Missing `IMessagingAuthorizer` already returned 503.

- The TypeScript client (#216) now rejects a 2xx response with an empty, non-JSON, or truncated JSON body with an `OpenConnectError` (`invalid_request`, response status, not retryable) instead of leaking a raw `SyntaxError`. The message never includes body text. 204 responses still resolve to `undefined`.

- LiveUI inference provider failures now return `inference_unavailable` and follow the configured fallback policy without incrementing `invalid_plans`; validator-rejected plans remain `invalid_plan`.

- `GET /openconnect/v1/components` (#184) no longer returns raw `AgentDefinition` objects. It returns `{ id, name, version }` for each agent the caller is granted through the `openconnect_agent` claim (one value per agent id, or `*` for all). Callers without the claim receive an empty list and unauthenticated callers receive 401. Instructions paths, policies, budgets, model requirements and operational workload identity references are no longer exposed.

- The TypeScript task client now sends the host's `message` and optional `sessionId` fields and returns the host's `id`, tenant, principal, and lifecycle state. Callers must replace the former `input`/`agentId` request and `taskId` response shape; the old request shape is rejected rather than silently dropping the prompt.

- Enabled Qdrant event indexing now requires a host-provided `IProjectionReader`; the default empty reader is rejected at startup. Skipped and failed deliveries have sanitized diagnostics, and skips have a separate metric outcome.

- Semantic memory search now returns relevance scores instead of always returning zero. Qdrant searches fail on a returned vector dimension mismatch rather than silently omitting the result.

- LiveUI compiled interactive targets now require confirmation by default when they expose activation, value-setting, or selection capabilities. This changes generated manifest hashes and can produce `approval_required` for hosts without a confirmation provider. Tabs and links remain conservative because static markup cannot prove their handlers are side-effect free.

- Made realtime voice transcript admission domain-neutral by default (#73).
  The SDK retains its existing best-final stream-end fallback but no longer applies
  Todo-specific early admission or word substitutions. Hosts can opt into additive
  `IVoiceTranscriptAdmissionPolicy` timing/text customization; this is not an
  authorization or rejection policy. Both Todo sample hosts explicitly retain their
  old behavior through shared registration. Applications depending on the previous
  implicit sample heuristics must register their own policy.

- Fixed speech synthesis worker failure handling (#66): transport/read failures now
  return generic 502 Problem Details and worker timeouts return 504. Worker 503 is
  preserved; worker 408/504 map to 504; all other unsuccessful worker statuses,
  including 401/403/429, map to 502 instead of being passed through. Clients relying
  on downstream 4xx passthrough should handle these gateway statuses instead.
  Caller cancellation propagates without a gateway error response or error log.
  Endpoint diagnostics contain only failure types or status codes, not request text,
  worker response bodies, exception details, or service tokens. Public APIs and
  caller authentication/validation behavior are unchanged.
  Host-configured HTTP client/delegating-handler logging remains host-owned; review
  those providers separately when configuring sensitive service diagnostics.
