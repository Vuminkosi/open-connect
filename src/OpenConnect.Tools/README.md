# OpenConnect.Tools

Tool plane for OpenConnect: catalog, broker, and per-call authorization
(`OpenConnect.Tools`) governing which tools agents may invoke.

## Install

```bash
dotnet add package OpenConnect.Tools
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using OpenConnect.Tools;

catalog.Register(
    new ToolRegistration(descriptor, jsonSchema, InvokeAsync: async (args, ct) => result),
    allowedAgents: [new AgentId("support")]);

JsonElement result = await broker.InvokeAsync(request, arguments);
```

`ToolCatalog.Register` (`ToolCatalog.cs`) registers a `ToolRegistration` and allowlists it
for the exact set of agents in `allowedAgents`. Shared tools are supported: any agent listed
in `allowedAgents` can discover and invoke the tool (still subject to `IToolAccessPolicy`,
schema validation, and per-agent `ToolApproval`). `ToolDescriptor.AgentId` identifies the
declaring owner only and is not implicitly allowlisted—omitting the owner from `allowedAgents`
denies the owner access (fail-closed).

`ToolBroker.InvokeAsync` (`ToolBroker.cs`) re-checks registration, allowlist membership,
policy, JSON Schema validation, and single-use approval on every call and throws
`ToolAuthorizationException` or `ToolValidationException` on denial. Output size is enforced
in UTF-8 bytes (`MaxOutputBytes`).

### Supported JSON Schema subset

`ToolCatalog.Register` validates schemas fail-closed and rejects unsupported keywords with
`ArgumentException`. Supported keywords:

- `type` (string or array of types, e.g. `["string", "null"]`; root must be `"object"` or `["object"]`)
- `properties`, `required` (string entries only), `additionalProperties` (boolean or sub-schema)
- `items` (boolean or sub-schema), `minItems`, `maxItems`
- `enum`, `const`
- `minLength`, `maxLength`, `pattern`
- `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`
- Annotation-only keywords (`$schema`, `$id`, `title`, `description`, `default`, `examples`, `$comment`, `deprecated`, `readOnly`, `writeOnly`)

### Single-use approvals and durable ledgers

`ToolAuthorizationService` defaults to `InMemoryToolApprovalLedger`, which evicts consumed
approval IDs once expired via `TimeProvider`. For multi-instance or restart-surviving replay
protection, supply a durable `IToolApprovalLedger` implementation via the
`ToolAuthorizationService(IToolAccessPolicy, TimeProvider?, IToolApprovalLedger?)` constructor.

In `ToolBroker.InvokeAsync`, a single-use approval is consumed before `tryReserveToolCall` is
consulted so replayed approvals cannot exhaust tool-call budgets; consequently, a denied
budget reservation or subsequent tool failure consumes the approval and requires a fresh
approval to retry.

## License

Same terms as the OpenConnect repository.
