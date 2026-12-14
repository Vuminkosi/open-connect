# 186 OpenConnect Cloud options were inert (T2)

Issue: #186. `RequirePrivacyEgressApproval`, `Routing.*` and `CloudAuthenticationMode.WorkloadCredential` were validated but never applied, so content left the host without approval and WorkloadCredential sent no Authorization header.

## Requirements
- AC-1: With `RequirePrivacyEgressApproval = true` (default), `ClassifyAsync`, `ChatAsync`, `StreamChatAsync`, `PlanLiveUIAsync` and `SynthesizeSpeechAsync` throw `OpenConnectCloudException` (`egress_approval_required`) with zero HTTP requests when no `IOpenConnectCloudEgressApproval` is registered. A denial (`egress_approval_denied`) or approval exception (`egress_approval_failed`) also blocks the call. Messages never contain request content.
- AC-2: Approval present and approving, or `RequirePrivacyEgressApproval = false`, sends the request. Health and capabilities are not gated. Cancellation is honored before sending.
- AC-3: `WorkloadCredential` sends `Authorization: Bearer <token>` from `IOpenConnectCloudCredentialProvider`, called per request. Tokens use the ApiKey format rules (1 to 512 chars, no whitespace or control chars). Invalid or failing tokens throw `credential_invalid` or `credential_unavailable` with no HTTP request and no token in messages. Tokens are never placed in URLs.
- AC-4: `WorkloadCredential` without a provider fails `ValidateOnStart` (DI) and the client constructor.
- AC-5: `Routing` is deliberately not enforced. Its default is `LocalOnly`, and this client has no local runtime, so enforcing it would reject every call and break all existing consumers. It is marked `[Obsolete]` and documented as reserved. Enum types and property shapes are unchanged, so `PublicAPI.Unshipped.txt` has no removals.
- AC-6: `PublicAPI.Unshipped.txt`, `src/OpenConnect.Client/README.md` and `CHANGELOG.md` document the changes.

## Design
New `Cloud/OpenConnectCloudHooks.cs`: `CloudEgressRequest(Capability, Endpoint)` (no content), `IOpenConnectCloudEgressApproval`, `IOpenConnectCloudCredentialProvider`. `OpenConnectCloudClient` gains a constructor taking both as optional parameters (marked `[ActivatorUtilitiesConstructor]`; the two-argument constructor stays). The approval check runs in `SendPostAsync`, `SendChatPostAsync` and `StreamChatAsync` before `CreateRequestAsync`, which resolves the workload token. `AddOpenConnectCloudEgressApproval` and `AddOpenConnectCloudWorkloadCredential` register delegate adapters; the options validator checks for a provider.

Security: fail closed by default, typed errors without content or tokens, provider/approval exceptions are not propagated or chained.

## Tasks and tests
`OpenConnectCloudClientTests`: no approval, denied and throwing approval (zero requests, all five operations for no approval), approved and opt-out send, health not gated, cancellation, WorkloadCredential bearer, missing/invalid/throwing provider, DI validation. Existing tests that send content set the opt-out explicitly.

## Rollback
Revert the commit. Consumers must register an approval (or set the opt-out) and a credential provider for WorkloadCredential; recorded in CHANGELOG.
