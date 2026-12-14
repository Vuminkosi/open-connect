# OpenConnect.Client

Typed .NET client for calling an OpenConnect gateway over HTTP: sessions, runs, and
related client operations from the `OpenConnect.Client` namespace.

## Install

```bash
dotnet add package OpenConnect.Client
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using OpenConnect.Client;

services.AddOpenConnectClient(new Uri("https://openconnect.example/"));

var client = provider.GetRequiredService<IOpenConnectClient>();
TaskRecord task = await client.CreateTaskAsync(new CreateTaskRequest(
    ClientTaskId: "client-1",
    IdempotencyKey: "idem-1",
    Message: "Hello"));
```

`AddOpenConnectClient` (`OpenConnectClientServiceCollectionExtensions.cs:5`) requires an
absolute HTTPS base address; `CreateTaskAsync` (`IOpenConnectClient.cs:5`) accepts a
`CreateTaskRequest` (`IOpenConnectClient.cs:39`). Server side: `MapOpenConnect` in
`OpenConnect.Hosting.AspNetCore`.

## Error codes

`OpenConnectClientException.ErrorCode` comes from the response's Problem Details body. A body
`code` of 1 to 64 ASCII letters, digits, `_` or `-` wins. Otherwise the code is the last path
segment of an absolute `https` `type` URI (for example `https://openconnect.dev/problems/idempotency-conflict`
gives `idempotency-conflict`), under the same character rules. Types that are longer than 256
characters, relative, non-https, or contain whitespace, control characters, userinfo, a query, a
fragment, a percent-escape or a `.`/`..` path segment give `null`. `Message` is fixed text and never includes the server's `title` or `detail`.

## OpenConnect Cloud client

`AddOpenConnectCloud` registers `IOpenConnectCloudClient` for the OpenConnect Cloud endpoint
(separate from the gateway client above). Options on `OpenConnectCloudOptions`:

| Option | Behavior |
| --- | --- |
| `Endpoint` | Required absolute HTTPS URI without user info, query or fragment. |
| `Authentication` | `ApiKey` (default) sends `ApiKey` as a bearer token. `WorkloadCredential` sends a token from `IOpenConnectCloudCredentialProvider`. |
| `ApiKey` | Required for `ApiKey`; at most 512 characters, no whitespace or control characters. |
| `RequirePrivacyEgressApproval` | Default `true`. Classification, chat, streaming chat, LiveUI planning, speech synthesis, analytics, and knowledge embeddings throw `OpenConnectCloudException` (`egress_approval_required`, `egress_approval_denied` or `egress_approval_failed`) before any HTTP request unless the registered `IOpenConnectCloudEgressApproval` approves. Set `false` to opt out explicitly. Health and capabilities calls are not gated. |
| `AllowInsecureLoopbackHttp` | Permits `http://` only for loopback endpoints. |
| `RequestTimeout` | Greater than zero, at most 5 minutes. |
| `Routing` | Reserved and `[Obsolete]`. Values are validated but never applied; the Cloud client always calls the configured endpoint. |

```csharp
services.AddOpenConnectCloud(o =>
{
    o.Endpoint = new Uri("https://cloud.example/");
    o.Authentication = CloudAuthenticationMode.WorkloadCredential;
});
services.AddOpenConnectCloudWorkloadCredential(ct => tokenSource.GetTokenAsync(ct)); // or register IOpenConnectCloudCredentialProvider
services.AddOpenConnectCloudEgressApproval((request, ct) => policy.AllowAsync(request.Capability, ct)); // or register IOpenConnectCloudEgressApproval
```

`WorkloadCredential` fails options validation at startup (and the `OpenConnectCloudClient` constructor throws)
when no credential provider is registered. The provider runs once per request, so cache tokens in the provider.
Invalid or unavailable tokens raise `credential_invalid` or `credential_unavailable` without echoing the token.
When constructing the client directly, pass the approval and provider to the four-argument constructor.

### Cloud capabilities

```csharp
var cloud = provider.GetRequiredService<IOpenConnectCloudClient>();

var health = await cloud.GetHealthReadyAsync();
var capabilities = await cloud.GetCapabilitiesAsync();
var classified = await cloud.ClassifyAsync(new CloudClassificationRequest(new CloudClassificationInput(Text: "Reset my password")));
var chat = await cloud.ChatAsync(new CloudChatRequest("default", new CloudChatInput([new CloudChatMessage("user", "Hello")])));
await foreach (var evt in cloud.StreamChatAsync(new CloudChatRequest("default", new CloudChatInput([new CloudChatMessage("user", "Hi")], Stream: true)))) { /* ... */ }
var plan = await cloud.PlanLiveUIAsync(new CloudLiveUIPlanRequest(new CloudLiveUIPlanInput("openconnect.liveui.plan-request/v1", "Open settings", new CloudLiveUIContext("/home", [new CloudLiveUIAvailableAction("nav.settings", "click")]), new CloudLiveUIGenerationOptions())));
var speech = await cloud.SynthesizeSpeechAsync(new CloudSpeechSynthesisRequest(new CloudSpeechSynthesisInput("Hello from OpenConnect")));
var analysis = await cloud.AnalyzeAsync(new CloudAnalyticsRequest(new CloudAnalyticsInput("latency_ms", "ms", "gateway.p95", [12.0, 14.5, 13.2, 48.0])));
var embeddings = await cloud.EmbedKnowledgeAsync(new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("passage", ["OpenConnect privacy firewall"])));
```

## License

Same terms as the OpenConnect repository.
