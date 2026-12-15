using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Stores;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class PrivacyTokenPurgeTests
{
    private static readonly TenantId TenantA = new(Ulid.NewUlid());
    private static readonly TenantId TenantB = new(Ulid.NewUlid());
    private static readonly SessionId SessionA = new(Ulid.NewUlid());
    private static readonly SessionId SessionB = new(Ulid.NewUlid());
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<(SqliteConnection Connection, ServiceProvider Provider)> CreateProviderAsync(
        Action<PrivacyTokenPurgeOptions>? configurePurge = null,
        TimeProvider? timeProvider = null)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        if (timeProvider is not null)
            services.AddSingleton(timeProvider);
        services.AddDbContext<RelationalPersistenceTests.ApplicationDbContext>(options =>
            options.UseSqlite(connection)
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, OpenConnectModelCacheKeyFactory>());
        services.AddOpenConnectEntityFramework<RelationalPersistenceTests.ApplicationDbContext>();
        if (configurePurge is not null)
            services.AddOpenConnectPrivacyTokenPurge<RelationalPersistenceTests.ApplicationDbContext>(configurePurge);

        var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RelationalPersistenceTests.ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync();
        }
        return (connection, provider);
    }

    private static async Task SeedTokensAsync(
        IServiceProvider provider,
        int expiredCount,
        int activeCount,
        DateTimeOffset nowUtc)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RelationalPersistenceTests.ApplicationDbContext>();

        for (var i = 0; i < expiredCount; i++)
        {
            var tenant = (i % 2 == 0) ? TenantA : TenantB;
            var session = (i % 2 == 0) ? SessionA : SessionB;
            db.Set<PrivacyTokenEntity>().Add(new PrivacyTokenEntity
            {
                Id = Guid.NewGuid(),
                TenantScope = tenant.Value.ToString(),
                PrincipalOrWorkloadScope = "user-expired",
                SessionId = Guid.NewGuid(),
                TokenId = $"[OC_EXPIRED_{i:D6}]",
                EntityType = "EMAIL",
                EncryptedValue = [1, 2, 3],
                Nonce = [],
                AuthenticationTag = [],
                WrappedDataKey = [],
                KeyProviderId = "envelope",
                KeyVersion = "v1",
                BindingDigest = $"digest-exp-{i}",
                CreatedUtc = nowUtc.AddHours(-2).UtcDateTime,
                ExpiresUtc = (i == 0 ? nowUtc : nowUtc.AddSeconds(-(i + 1))).UtcDateTime
            });
            _ = session;
        }

        for (var i = 0; i < activeCount; i++)
        {
            var tenant = (i % 2 == 0) ? TenantA : TenantB;
            db.Set<PrivacyTokenEntity>().Add(new PrivacyTokenEntity
            {
                Id = Guid.NewGuid(),
                TenantScope = tenant.Value.ToString(),
                PrincipalOrWorkloadScope = "user-active",
                SessionId = Guid.NewGuid(),
                TokenId = $"[OC_ACTIVE_{i:D6}]",
                EntityType = "EMAIL",
                EncryptedValue = [4, 5, 6],
                Nonce = [],
                AuthenticationTag = [],
                WrappedDataKey = [],
                KeyProviderId = "envelope",
                KeyVersion = "v1",
                BindingDigest = $"digest-act-{i}",
                CreatedUtc = nowUtc.AddMinutes(-5).UtcDateTime,
                ExpiresUtc = nowUtc.AddMinutes(30).UtcDateTime
            });
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task DeleteExpiredAsync_DrainsBacklogAbove500RowsAndPreservesUnexpiredAcrossTenants()
    {
        var (connection, provider) = await CreateProviderAsync();
        await using var _ = connection;
        await using var __ = provider;

        await SeedTokensAsync(provider, expiredCount: 650, activeCount: 10, nowUtc: Start);

        await using (var scope = provider.CreateAsyncScope())
        {
            var vault = scope.ServiceProvider.GetRequiredService<IPrivacyTokenVault>();
            await vault.DeleteExpiredAsync(Start);
        }

        await using (var verifyScope = provider.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<RelationalPersistenceTests.ApplicationDbContext>();
            var remaining = await db.Set<PrivacyTokenEntity>().AsNoTracking().ToListAsync();
            Assert.Equal(10, remaining.Count);
            Assert.All(remaining, row => Assert.True(row.ExpiresUtc > Start.UtcDateTime));
            Assert.Equal(5, remaining.Count(r => r.TenantScope == TenantA.Value.ToString()));
            Assert.Equal(5, remaining.Count(r => r.TenantScope == TenantB.Value.ToString()));
        }
    }

    [Fact]
    public async Task HostedPurgeService_PurgesBacklogInBoundedBatchesAndRespectsCancellation()
    {
        var clock = new FixedClock(Start);
        var (connection, provider) = await CreateProviderAsync(
            options =>
            {
                options.Interval = TimeSpan.FromMinutes(1);
                options.BatchSize = 200;
                options.MaxBatchesPerSweep = 2;
            },
            clock);
        await using var _ = connection;
        await using var __ = provider;

        await SeedTokensAsync(provider, expiredCount: 650, activeCount: 6, nowUtc: Start);

        var purgeService = provider.GetRequiredService<EfPrivacyTokenPurgeService<RelationalPersistenceTests.ApplicationDbContext>>();
        var hostedServices = provider.GetServices<IHostedService>();
        Assert.Contains(hostedServices, s => ReferenceEquals(s, purgeService));

        // Cancelled token throws without deleting.
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => purgeService.PurgeOnceAsync(cts.Token));
        }

        // First bounded sweep: 2 batches * 200 = 400 deleted.
        var firstSweep = await purgeService.PurgeOnceAsync();
        Assert.Equal(400, firstSweep);

        // Second bounded sweep: remaining 250 deleted.
        var secondSweep = await purgeService.PurgeOnceAsync();
        Assert.Equal(250, secondSweep);

        // Third sweep: nothing left to delete.
        var thirdSweep = await purgeService.PurgeOnceAsync();
        Assert.Equal(0, thirdSweep);

        await using var verifyScope = provider.CreateAsyncScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<RelationalPersistenceTests.ApplicationDbContext>();
        var remaining = await db.Set<PrivacyTokenEntity>().AsNoTracking().ToListAsync();
        Assert.Equal(6, remaining.Count);
        Assert.All(remaining, row => Assert.True(row.ExpiresUtc > Start.UtcDateTime));
    }

    [Fact]
    public void PurgeOptionsValidator_RejectsInvalidBounds()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOpenConnectPrivacyTokenPurge<RelationalPersistenceTests.ApplicationDbContext>(o =>
        {
            o.Interval = TimeSpan.Zero;
            o.BatchSize = 0;
            o.MaxBatchesPerSweep = 0;
        });
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<PrivacyTokenPurgeOptions>>().Value);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
