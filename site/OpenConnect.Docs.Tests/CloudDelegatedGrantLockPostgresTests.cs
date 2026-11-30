using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

[Collection("Cloud PostgreSQL")]
public sealed class CloudDelegatedGrantLockPostgresTests
{
    [CloudPostgresFact]
    public async Task LockedGrantDeniesRevokedMembershipAndNonInferenceCapabilities()
    {
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_TEST_DATABASE")).Options;
        var factory = new Factory(options);
        await using (var setup = factory.CreateDbContext()) await setup.Database.MigrateAsync();
        var subject = new CloudSubject("test-issuer", Guid.NewGuid().ToString("N"));
        var store = new EfCloudTenantStore(factory, TimeProvider.System);
        var tenant = await store.CreateTenantAsync(subject, "Delegated grant", default);
        var app = (await store.CreateApplicationAsync(subject, tenant.Id, "App", "Development", default)).Application!;
        using var issuer = new CloudApplicationGrantIssuer(factory, TimeProvider.System, new byte[32]);
        Assert.Equal("succeeded", (await issuer.IssueAsync(subject, tenant.Id, app.Id, default)).Status);
        CloudApplicationGrant grant;
        await using (var db = factory.CreateDbContext()) grant = await db.ApplicationGrants.SingleAsync(x => x.TenantId == tenant.Id);
        var credential = new CloudCredential { Id = Guid.NewGuid(), TenantId = tenant.Id, ApplicationId = app.Id,
            Environment = "Development", KeyHash = new byte[32], Fingerprint = "fingerprint", Scopes = "[\"inference.chat\"]",
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAtUnix),
            DelegatedGrantTokenId = grant.TokenId, DelegatedTaskId = Ulid.NewUlid().ToString() };
        async Task<bool> Check(string capability)
        {
            await using var db = factory.CreateDbContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            return await EfCloudDelegatedGrantLock.IsAllowedAsync(db, credential, capability, TimeProvider.System, default);
        }
        Assert.True(await Check("inference.chat"));
        Assert.False(await Check("classification.classify"));
        await using (var db = factory.CreateDbContext())
        {
            var membership = await db.Memberships.SingleAsync(x => x.TenantId == tenant.Id);
            membership.Revision++;
            await db.SaveChangesAsync();
        }
        Assert.False(await Check("inference.chat"));
    }

    private sealed class Factory(DbContextOptions<CloudControlPlaneDbContext> options) : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => new(options);
    }
}
