using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Stores;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class EfApprovalStoreExpiryTests
{
    private static readonly TenantId Tenant = new(Ulid.NewUlid());
    private static readonly PrincipalId Principal = new(Ulid.NewUlid());
    private static readonly TaskId Task = new(Ulid.NewUlid());
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CreateAsync_persists_expiry_and_GetAsync_hides_it_at_the_boundary()
    {
        var (connection, db) = await OpenAsync();
        await using var _ = connection;
        await using var __ = db;
        var clock = new TestClock(Start);
        var store = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(db, clock);
        var expiresAt = Start.AddMinutes(5);
        var record = new ApprovalRecord(Guid.NewGuid(), Tenant, Principal, Task, "pending", null)
        {
            ExpiresAt = expiresAt
        };
        await store.CreateAsync(record);

        var row = await db.Set<ApprovalEntity>().AsNoTracking().SingleAsync(x => x.ApprovalId == record.Id);
        Assert.Equal(expiresAt.UtcDateTime, row.ExpiresUtc);
        Assert.Equal(expiresAt, (await store.GetAsync(record.Id, Tenant, Principal))!.ExpiresAt);

        clock.Now = expiresAt;
        Assert.Null(await store.GetAsync(record.Id, Tenant, Principal));
        Assert.Equal(1, await db.Set<ApprovalEntity>().CountAsync(x => x.ApprovalId == record.Id));
    }

    [Fact]
    public async Task DecideAsync_rejects_expired_approval_without_mutating_it()
    {
        var (connection, db) = await OpenAsync();
        await using var _ = connection;
        await using var __ = db;
        var clock = new TestClock(Start);
        var store = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(db, clock);
        var expiresAt = Start.AddMinutes(5);
        var record = new ApprovalRecord(Guid.NewGuid(), Tenant, Principal, Task, "pending", null)
        {
            ExpiresAt = expiresAt
        };
        await store.CreateAsync(record);
        clock.Now = expiresAt;

        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.DecideAsync(record.Id, Tenant, Principal, "approved"));

        var row = await db.Set<ApprovalEntity>().AsNoTracking().SingleAsync(x => x.ApprovalId == record.Id);
        Assert.Equal("pending", row.State);
        Assert.Null(row.Decision);
        Assert.Null(row.DecidedUtc);
    }

    [Fact]
    public async Task DecideAsync_preserves_valid_approval_behavior()
    {
        var (connection, db) = await OpenAsync();
        await using var _ = connection;
        await using var __ = db;
        var clock = new TestClock(Start);
        var store = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(db, clock);
        var expiresAt = Start.AddMinutes(5);
        var record = new ApprovalRecord(Guid.NewGuid(), Tenant, Principal, Task, "pending", null)
        {
            ExpiresAt = expiresAt
        };
        await store.CreateAsync(record);
        clock.Now = expiresAt.AddMinutes(-1);

        await store.DecideAsync(record.Id, Tenant, Principal, "approved");

        var decided = await store.GetAsync(record.Id, Tenant, Principal);
        Assert.Equal("decided", decided!.State);
        Assert.Equal("approved", decided.Decision);
        Assert.Equal(expiresAt, decided.ExpiresAt);
    }

    [Fact]
    public async Task CreateAsync_uses_legacy_thirty_day_default()
    {
        var (connection, db) = await OpenAsync();
        await using var _ = connection;
        await using var __ = db;
        var clock = new TestClock(Start);
        var store = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(db, clock);
        var record = new ApprovalRecord(Guid.NewGuid(), Tenant, Principal, Task, "pending", null);

        var returned = await store.CreateAsync(record);

        var expectedExpiry = Start.AddDays(30);
        var row = await db.Set<ApprovalEntity>().AsNoTracking().SingleAsync(x => x.ApprovalId == record.Id);
        Assert.Same(record, returned);
        Assert.Null(record.ExpiresAt);
        Assert.Equal(expectedExpiry.UtcDateTime, row.ExpiresUtc);
        Assert.Equal(expectedExpiry, (await store.GetAsync(record.Id, Tenant, Principal))!.ExpiresAt);
    }

    private static async Task<(SqliteConnection Connection, RelationalPersistenceTests.ApplicationDbContext Db)> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new RelationalPersistenceTests.ApplicationDbContext(
            new DbContextOptionsBuilder<RelationalPersistenceTests.ApplicationDbContext>()
                .UseSqlite(connection)
                .ReplaceService<IModelCacheKeyFactory, OpenConnectModelCacheKeyFactory>()
                .Options,
            true);
        await db.Database.EnsureCreatedAsync();
        return (connection, db);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
