using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Metering;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Metering;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class EfMeteringStoreTests
{
    private static (SqliteConnection Connection, OpenConnectDbContext Db) CreateSqliteDb()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new OpenConnectDbContext(options);
        db.Database.EnsureCreated();
        return (connection, db);
    }

    [Fact]
    public async Task EfUsageLedger_is_idempotent_by_event_id_and_tenant_scoped()
    {
        var (conn, db) = CreateSqliteDb();
        await using var _ = conn;
        await using var __ = db;

        var ledger = new EfUsageLedger(db);
        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());

        var ev = new ModelUsageEvent(
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            "openai",
            "gpt-4o-mini",
            new NormalizedUsage(new UsageQuantity(500, 250)),
            0.05m,
            CostState.Known,
            UsageProvenance.ProviderReported)
        {
            TenantId = tenantA
        };

        Assert.True(await ledger.AppendAsync(ev));
        Assert.False(await ledger.AppendAsync(ev)); // idempotent retry

        var conflicting = ev with { Cost = 0.99m };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ledger.AppendAsync(conflicting));

        var rowsA = await ledger.ListByTenantAsync(tenantA);
        var rowsB = await ledger.ListByTenantAsync(tenantB);
        Assert.Single(rowsA);
        Assert.Equal(ev.EventId, rowsA[0].EventId);
        Assert.Empty(rowsB);
    }

    [Fact]
    public void EfBudgetGuard_enforces_limits_missing_cost_policy_and_tenant_isolation()
    {
        var (conn, db) = CreateSqliteDb();
        using var _ = conn;
        using var __ = db;

        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());

        var guardA = new EfBudgetGuard(db, tenantA, MissingCostPolicy.Deny);
        var guardB = new EfBudgetGuard(db, tenantB, MissingCostPolicy.TreatAsReserved);

        guardA.ConfigureLimit("chat", 5.00m);

        // Tenant B cannot spend or read Tenant A's budget.
        Assert.Null(guardB.TryReserve("chat", 1.00m));
        Assert.Equal(0m, guardB.Spent("chat"));

        // Tenant A reserves and settles actual cost.
        var r1 = guardA.TryReserve("chat", 2.00m);
        Assert.NotNull(r1);
        guardA.Settle(r1!, 1.25m);
        Assert.Equal(1.25m, guardA.Spent("chat"));

        // Exceeding remaining limit (3.75m) fails closed.
        Assert.Null(guardA.TryReserve("chat", 4.00m));

        // Unknown cost with MissingCostPolicy.Deny charges reserved estimate and blocks scope.
        var r2 = guardA.TryReserve("chat", 1.00m);
        Assert.NotNull(r2);
        guardA.Settle(r2!, null);
        Assert.Equal(2.25m, guardA.Spent("chat"));
        Assert.Null(guardA.TryReserve("chat", 0.01m));
    }
}
