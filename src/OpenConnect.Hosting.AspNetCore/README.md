# OpenConnect.Hosting.AspNetCore

ASP.NET Core hosting for OpenConnect: endpoint route builders that expose sessions and
execution over HTTP (`OpenConnect.Hosting.AspNetCore`,
`OpenConnect.Hosting.AspNetCore.Execution`).

## Install

```bash
dotnet add package OpenConnect.Hosting.AspNetCore
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;

services.AddOpenConnectTaskExecution();
app.MapOpenConnect();
```

`AddOpenConnectTaskExecution` (`Execution/HostTaskExecutionServiceCollectionExtensions.cs:16`)
registers the task executor; `MapOpenConnect` (`EndpointRouteBuilderExtensions.cs:24`)
exposes the session/execution endpoints. Register `OpenConnect.Core` services first.

## Optional worker capability monitoring

Hosts can opt in to polling private worker capability endpoints. The monitor
registers only explicitly scoped logical IDs that the corresponding worker
reports as ready, and marks those IDs stale when the response is unavailable,
invalid or no longer advertises them. It supports the structured expansion-worker
response and the existing inference worker response. The configured IDs must be
exclusively owned by this monitor in the host registry; do not register them
from another component. The registry lease must exceed the polling interval and
the time needed to poll all configured sources.

```csharp
using OpenConnect.Hosting.AspNetCore;

services.AddOpenConnectWorkerCapabilityMonitor([
    new WorkerCapabilitySource("<protected-unix-socket>", "<worker-token>", ["documents.analyze"]),
    new WorkerCapabilitySource("https://<private-knowledge-worker>", "<worker-token>", ["knowledge.embed", "knowledge.rerank"]),
    new WorkerCapabilitySource("https://<private-inference-worker>", "<worker-token>", ["documents.extract"], inference: true)
]);
```

Use protected Unix sockets or HTTPS with verified server identity. Plain HTTP
requires explicit opt-in and an isolated, protected network. Supply credentials
from the host secret store. The monitor is disabled unless registered, and it
uses a 15-second polling interval by default. A ready advertisement is a
readiness signal, not an entitlement, privacy authorization, or proof of a
successful execution. The authenticated `/capabilities/ready` endpoint returns
ready, non-expired host registry descriptors; applications still authorize and
privacy-screen each worker request.

## Session event WebSocket authorization

`GET /openconnect/v1/sessions/{id}/events` upgrades to a WebSocket. Authentication and
session ownership are checked before the upgrade and then re-checked while the stream is open:

- **Expiry.** The deadline comes from `AuthenticationProperties.ExpiresUtc` of the default
  authentication scheme, or the numeric `exp` claim (Unix seconds) when that is absent. It is
  enforced on every poll iteration (about every 50 ms) and before each event is sent. A token with
  no expiry never times out on its own.
- **Ownership.** At most every 5 seconds (`SessionStreamAuthorizationOptions.RecheckInterval`,
  minimum 100 ms) the host confirms the session still exists and still belongs to the same tenant and principal.
- **Revocation hook.** Register an `ISessionStreamAuthorizationValidator` to revoke a live stream.
  It runs at the same interval and each call is limited to
  `SessionStreamAuthorizationOptions.ValidatorTimeout` (default 5 seconds); a timeout is treated
  as a failure. Without it, only expiry and ownership are enforced.

Hosts tune both values through the options pattern:

```csharp
services.Configure<SessionStreamAuthorizationOptions>(o =>
{
    o.RecheckInterval = TimeSpan.FromSeconds(2);
    o.ValidatorTimeout = TimeSpan.FromSeconds(1);
});
```

On failure the server closes the socket and sends no further events:

| Condition | Close status | Reason text |
| --- | --- | --- |
| Authentication expired | 1008 (policy violation) | `authentication expired` |
| Session removed, reassigned, or hook returned `false` | 1008 (policy violation) | `authorization revoked` |
| Hook threw or timed out (fails closed) | 1011 (internal error) | `authorization check failed` |

Reason texts are fixed and never contain token data. Clients should treat these closes as
non-retryable until they hold a fresh credential. After re-authenticating, reconnect and pass
`afterSequence=<last received sequence>` to resume without gaps or duplicates.

## License

Same terms as the OpenConnect repository.

## Voice transcript admission customization

The realtime voice relay is domain-neutral by default: it retains its existing
best-final transcript at stream end without application-specific rewriting or early
admission. Provider whitespace trimming, longest-segment selection and accumulated
final-segment merging are unchanged; “unchanged text” refers to that accumulated
transcript, not raw provider frames.

Hosts can register a scoped or singleton `IVoiceTranscriptAdmissionPolicy` using
`services.AddScoped<IVoiceTranscriptAdmissionPolicy, MyVoicePolicy>()` (or
`AddSingleton` for a stateless policy). `ShouldAdmitEarly` sees authoritative
accumulated text. Returning `false` only delays admission: the stream-end fallback
still admits the best final transcript. `NormalizeTranscript` returns non-null task
text for either path. The same policy instance is used throughout one relay.

This is **not** an authorization, rejection, or filtering hook. Identity, session,
existing capture/epoch deduplication and task authorization remain host-enforced;
normalization never grants permission. Custom policies are trusted host code and
must not log transcript contents or treat their decision as task authorization.

The Todo sample explicitly registers its legacy early-admission and word-correction
policy in shared `AddMetaTodoIntegration`, used by both Blazor and worker-host sample
entry points. A pre-registered application policy takes precedence. SDK applications
that relied on the old sample-specific behavior must explicitly opt into their own
policy; none is installed by the core host registration.
