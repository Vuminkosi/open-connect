# OpenConnect.Metering

Usage metering and budgets for OpenConnect: model-usage records and budget guards
(`OpenConnect.Metering`) that cap spend per scope before work is performed.

## Install

```bash
dotnet add package OpenConnect.Metering
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Agents.Execution;
using OpenConnect.Metering;

var tenant = new TenantId(Ulid.NewUlid());
services.AddOpenConnectMetering(o => o
    .AddPrice("openai", "gpt-4o-mini", new ModelPrice(0.15m, 0.60m))
    .SetTenantBudget(tenant, limit: 25.00m, scope: "support"));

// Decorate after FirewallGuardedChatClient so egress screening runs before budget reservation:
var metered = new MeteredChatClient(guardedClient, guard, meter, ledger,
    new MeteredChatClientOptions("openai", "gpt-4o-mini", tenant, EstimatedCostPerCall: 0.05m, Scope: "support"));
```

`InMemoryBudgetGuard` and `InMemoryUsageLedger` enforce process-local limits;
`OpenConnect.Persistence.EFCore` provides `EfBudgetGuard` and `EfUsageLedger`
(via `modelBuilder.ApplyOpenConnectMeteringModel()`) for durable, tenant-scoped persistence.

## License

Same terms as the OpenConnect repository.
