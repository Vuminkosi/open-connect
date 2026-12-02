using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionDeviceEnrollmentAuthorizerTests
{
    [Fact]
    public async Task DeviceStateReaderRequiresExactVerifiedDevice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        await using var db = new OpenConnectDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var principal = new PrincipalId(Ulid.NewUlid());
        var deviceId = new DeviceId(Ulid.NewUlid());
        var app = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        var record = new DeviceRecord(tenant, app, principal, deviceId, DevicePlatform.Android, "phone", "public-key", "fingerprint",
            DeviceStatus.Verified, now, now);
        await store.UpsertDeviceAsync(record);
        var grant = new ScopedIdentityGrant("token", cloud, tenant, app, principal, deviceId.Value.ToString(), "messaging.device", now.AddMinutes(5));
        var reader = new ProductionDeviceStateReader(store);
        Assert.True(await reader.IsActiveAsync(grant, default));
        Assert.False(await reader.IsActiveAsync(grant with { ApplicationId = Guid.NewGuid().ToString("D") }, default));
        Assert.False(await reader.IsActiveAsync(grant with { PrincipalId = new PrincipalId(Ulid.NewUlid()) }, default));
        await store.UpsertDeviceAsync(record with { Status = DeviceStatus.Revoked, RevokedAt = now });
        Assert.False(await reader.IsActiveAsync(grant, default));
    }

    [Fact]
    public async Task RequiresExactIdentityRouteAndLiveStepUpAuthority()
    {
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/devices/enrollment";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("scope", "docs.assistant"), new Claim("token_id", "token"), new Claim("exp", expiry)
        ], ProductionAuthenticationHandler.SchemeName));
        var authority = new Authority { Allowed = true };
        var revocations = new Revocations();
        var authorizer = new ProductionDeviceEnrollmentAuthorizer(new HttpContextAccessor { HttpContext = context }, authority, revocations, TimeProvider.System);
        Assert.True((await authorizer.AuthorizeInitiateAsync(tenant, app, principal)).Allowed);
        Assert.False((await authorizer.AuthorizeInitiateAsync(tenant, Guid.NewGuid().ToString("D"), principal)).Allowed);
        Assert.False((await authorizer.AuthorizeConfirmAsync(tenant, app, principal, new EnrollmentId(Ulid.NewUlid()))).Allowed);
        authority.Allowed = false;
        Assert.False((await authorizer.AuthorizeInitiateAsync(tenant, app, principal)).Allowed);
        authority.Allowed = true;
        revocations.Revoked = true;
        Assert.False((await authorizer.AuthorizeInitiateAsync(tenant, app, principal)).Allowed);
    }

    private sealed class Revocations : ISharedIdentityRevocationStore
    {
        public bool Revoked { get; set; }
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => Revoked;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) => Revoked = true;
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) => Revoked = true;
    }

    private sealed class Authority : IProductionGrantAuthority
    {
        public bool Allowed { get; set; }
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
        public ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Allowed);
        public ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
