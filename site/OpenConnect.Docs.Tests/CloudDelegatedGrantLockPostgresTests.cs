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
        await using (var setup = factory.CreateDbContext())
            await setup.Database.MigrateAsync();
        var subject = new CloudSubject("test-issuer", Guid.NewGuid().ToString("N"));
        var store = new EfCloudTenantStore(factory, TimeProvider.System);
        var tenant = await store.CreateTenantAsync(subject, "Delegated grant", default);
        var app = (await store.CreateApplicationAsync(subject, tenant.Id, "App", "Development", default)).Application!;
        using var issuer = new CloudApplicationGrantIssuer(factory, TimeProvider.System, new byte[32]);
        Assert.Equal("succeeded", (await issuer.IssueAsync(subject, tenant.Id, app.Id, default, DateTimeOffset.UtcNow.ToUnixTimeSeconds())).Status);
        CloudApplicationGrant grant;
        await using (var db = factory.CreateDbContext())
            grant = await db.ApplicationGrants.SingleAsync(x => x.TenantId == tenant.Id);
        var credential = new CloudCredential
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            ApplicationId = app.Id,
            Environment = "Development",
            KeyHash = new byte[32],
            Fingerprint = "fingerprint",
            Scopes = "[\"inference.chat\"]",
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAtUnix),
            DelegatedGrantTokenId = grant.TokenId,
            DelegatedTaskId = Ulid.NewUlid().ToString()
        };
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
            var capability = await db.Capabilities.SingleAsync(x => x.Id == "inference.chat");
            capability.PlatformAvailability = "available";
            capability.Dependencies = "[]";
            db.TenantEntitlements.Add(new CloudTenantEntitlement { TenantId = tenant.Id, CapabilityId = "inference.chat", PlanGranted = true, Revision = 1 });
            db.TenantCapabilitySelections.Add(new CloudTenantCapabilitySelection { TenantId = tenant.Id, CapabilityId = "inference.chat", Enabled = true, Revision = 1 });
            db.ApplicationCapabilitySelections.Add(new CloudApplicationCapabilitySelection { TenantId = tenant.Id, ApplicationId = app.Id, CapabilityId = "inference.chat", Enabled = true, Revision = 1 });
            await db.SaveChangesAsync();
        }
        var authority = new CloudApplicationGrantAuthority(factory, TimeProvider.System);
        var delegatedAuthority = new CloudDelegatedCredentialAuthority(factory, authority, TimeProvider.System);
        var delegatedIssuer = new CloudDelegatedCredentialIssuer(factory, authority, delegatedAuthority, TimeProvider.System);
        var check = new CloudApplicationGrantCheck(tenant.Id, app.Id, grant.PrincipalId, grant.TokenId, grant.Scope, null, grant.ExpiresAtUnix);
        Assert.True(await authority.IsStepUpAuthorizedAsync(check, default));
        var deviceId = Ulid.NewUlid().ToString();
        Assert.Equal("succeeded", (await issuer.IssueDeviceAsync(tenant.Id, app.Id, grant.PrincipalId, deviceId, default)).Status);
        var request = new CloudDelegatedCredentialRequest(check, credential.DelegatedTaskId!);
        var issued = await delegatedIssuer.IssueAsync(request, default);
        Assert.Equal("succeeded", issued.Status);
        await using (var audit = factory.CreateDbContext())
            Assert.Single(await audit.AuditEvents.Where(x => x.TenantId == tenant.Id && x.Action == "credential.delegated").ToListAsync());
        var credentialService = new CloudCredentialService(new EfCloudCredentialStore(factory), TimeProvider.System, delegatedAuthority);
        Assert.NotNull(await credentialService.ValidateAsync(issued.Secret, default));
        await Assert.ThrowsAsync<DbUpdateException>(() => delegatedIssuer.IssueAsync(request, default));
        await using (var db = factory.CreateDbContext())
        {
            var membership = await db.Memberships.SingleAsync(x => x.TenantId == tenant.Id);
            membership.Revision++;
            await db.SaveChangesAsync();
        }
        Assert.False(await Check("inference.chat"));
        Assert.False(await authority.IsStepUpAuthorizedAsync(check, default));
        Assert.Null(await credentialService.ValidateAsync(issued.Secret, default));
    }

    private sealed class Factory(DbContextOptions<CloudControlPlaneDbContext> options) : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => new(options);
    }
}
