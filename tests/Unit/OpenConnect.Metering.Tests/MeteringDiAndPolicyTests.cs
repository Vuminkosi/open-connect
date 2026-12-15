using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Metering;
using Xunit;

namespace OpenConnect.Metering.Tests;

public sealed class MeteringDiAndPolicyTests
{
    [Fact]
    public void AddOpenConnectMetering_resolves_all_services()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var services = new ServiceCollection();
        services.AddOpenConnectMetering(o => o
            .AddPrice("openai", "gpt-4o-mini", new ModelPrice(0.15m, 0.60m))
            .SetTenantBudget(tenant, 10.00m, "chat"));

        using var provider = services.BuildServiceProvider();

        var catalog = provider.GetRequiredService<IPriceCatalog>();
        var meter = provider.GetRequiredService<IModelUsageMeter>();
        var guard = provider.GetRequiredService<IBudgetGuard>();
        var ledger = provider.GetRequiredService<IUsageLedger>();

        Assert.NotNull(catalog.Find("openai", "gpt-4o-mini"));
        Assert.Null(catalog.Find("openai", "unknown-model"));
        Assert.NotNull(meter);
        Assert.NotNull(guard);
        Assert.NotNull(ledger);

        var scope = BudgetScope.ForTenant(tenant, "chat");
        var reservation = guard.TryReserve(scope, 1.00m);
        Assert.NotNull(reservation);
        guard.Release(reservation!);
    }

    [Fact]
    public void Unknown_model_yields_unknown_cost_state_and_null_cost_handled_by_missing_cost_policy()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var catalog = new InMemoryPriceCatalog();
        var meter = new DefaultModelUsageMeter(catalog);
        var raw = new ModelUsageEvent(
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            "openai",
            "unpriced-model",
            new NormalizedUsage(new UsageQuantity(1000, 500)),
            Cost: null,
            CostState.Unknown,
            UsageProvenance.ProviderReported)
        {
            TenantId = tenant
        };

        var normalized = meter.Normalize(raw);
        Assert.Equal(CostState.Unknown, normalized.CostState);
        Assert.Null(normalized.Cost);

        var scope = BudgetScope.ForTenant(tenant);
        var denyGuard = new InMemoryBudgetGuard(new Dictionary<string, decimal> { [scope] = 10m }, MissingCostPolicy.Deny);
        var res = denyGuard.TryReserve(scope, 1m);
        Assert.NotNull(res);
        denyGuard.Settle(res!, normalized.Cost);
        Assert.Equal(1m, denyGuard.Spent(scope));
        // MissingCostPolicy.Deny blocks further reservations after an unknown-cost settle.
        Assert.Null(denyGuard.TryReserve(scope, 0.01m));
    }

    [Fact]
    public async Task InMemoryUsageLedger_and_BudgetScope_isolate_tenants()
    {
        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());

        var scopeA = BudgetScope.ForTenant(tenantA, "agent");
        var scopeB = BudgetScope.ForTenant(tenantB, "agent");
        Assert.NotEqual(scopeA, scopeB);

        var guard = new InMemoryBudgetGuard(new Dictionary<string, decimal> { [scopeA] = 5m });
        Assert.NotNull(guard.TryReserve(scopeA, 1m));
        Assert.Null(guard.TryReserve(scopeB, 1m));

        var ledger = new InMemoryUsageLedger();
        var evA = new ModelUsageEvent(Ulid.NewUlid(), Ulid.NewUlid(), "openai", "gpt-4o-mini",
            new NormalizedUsage(new UsageQuantity(100, 50)), 0.01m, CostState.Known, UsageProvenance.ProviderReported)
        {
            TenantId = tenantA
        };
        Assert.True(await ledger.AppendAsync(evA));
        Assert.Single(ledger.GetByTenant(tenantA));
        Assert.Empty(ledger.GetByTenant(tenantB));
    }
}
