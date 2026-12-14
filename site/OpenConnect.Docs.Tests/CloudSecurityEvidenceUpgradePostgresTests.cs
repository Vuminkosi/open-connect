using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenConnect.Abstractions;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

[Collection("Cloud PostgreSQL")]
public sealed class CloudSecurityEvidenceUpgradePostgresTests
{
    [CloudUpgradePostgresFact]
    public async Task UpgradePreservesTenantAndApplicationAndCreatesEvidenceStorage()
    {
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_UPGRADE_TEST_DATABASE")).Options;
        IDbContextFactory<CloudControlPlaneDbContext> factory = new Factory(options);
        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
            await db.GetService<IMigrator>().MigrateAsync("20261125000400_AddHostPrivacyReceiptMetadata");
        }

        var owner = new CloudSubject("test-issuer", Guid.NewGuid().ToString("N"));
        var tenants = new EfCloudTenantStore(factory, TimeProvider.System);
        var tenant = await tenants.CreateTenantAsync(owner, "Evidence upgrade", default);
        var application = (await tenants.CreateApplicationAsync(owner, tenant.Id, "Existing application", "Development", default)).Application!;
        var eventId = Guid.NewGuid();

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.True(await db.Tenants.AnyAsync(x => x.Id == tenant.Id));
            Assert.True(await db.Applications.AnyAsync(x => x.Id == application.Id && x.TenantId == tenant.Id));
            Assert.True(await db.Memberships.AnyAsync(x => x.TenantId == tenant.Id && x.SubjectIssuer == owner.Issuer && x.SubjectId == owner.SubjectId));
            await db.Database.MigrateAsync();
        }

        var evidence = new EfCloudSecurityEvidenceStore<CloudControlPlaneDbContext>(factory);
        var timestamp = DateTimeOffset.UtcNow;
        SecurityEvidenceEvent CreateEvent(Guid id, Guid eventTenant) => SecurityEvidenceEvent.Create(
            id, "upgrade-test", eventTenant.ToString("D"), application.Id.ToString("D"), timestamp,
            "privacy", "gateway", "rules", "1", "1", SecurityInspectionStatus.Completed,
            SecurityEvidenceDecision.Allow, SecurityEnforcementOutcome.Executed, "allowed");
        var first = CreateEvent(eventId, tenant.Id);
        var second = CreateEvent(Guid.NewGuid(), tenant.Id);
        Assert.True((await evidence.RecordAsync(first)).Recorded);
        Assert.True((await evidence.RecordAsync(first)).Deduplicated);
        Assert.True((await evidence.RecordAsync(second)).Recorded);
        Assert.True((await evidence.RecordAsync(CreateEvent(Guid.NewGuid(), Guid.NewGuid()))).Recorded);
        var page = evidence.Query(tenant.Id, new CloudSecurityEvidenceFilter(Take: 1));
        Assert.Single(page.Events);
        Assert.True(page.HasMore);
        var next = evidence.Query(tenant.Id, new CloudSecurityEvidenceFilter(
            Take: 1, CursorOccurredAtUtc: page.NextCursorOccurredAtUtc, CursorEventId: page.NextCursorEventId));
        Assert.Single(next.Events);
        Assert.NotEqual(page.Events[0].EventId, next.Events[0].EventId);
        Assert.False(next.HasMore);
        Assert.Null(evidence.GetById(Guid.NewGuid(), eventId));

        await using var verify = await factory.CreateDbContextAsync();
        Assert.True(await verify.Set<CloudSecurityEvidenceEntity>().AnyAsync(x => x.TenantId == tenant.Id.ToString("D") && x.EventId == eventId));
        Assert.True(await verify.Applications.AnyAsync(x => x.Id == application.Id && x.TenantId == tenant.Id));
    }

    private sealed class Factory(DbContextOptions<CloudControlPlaneDbContext> options) : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => new(options);
    }
}
