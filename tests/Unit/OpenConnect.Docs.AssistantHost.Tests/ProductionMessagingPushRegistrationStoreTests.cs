using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionMessagingPushRegistrationStoreTests
{
    [ApplicationMigrationPostgresFact]
    public async Task ConcurrentRegistrationLeavesOnlyOneActivePushTarget()
    {
        var adminOptions = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")) { Pooling = false };
        var databaseName = "oc_push_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(adminOptions.ConnectionString);
        await admin.OpenAsync();
        var created = false;
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
                await create.ExecuteNonQueryAsync();
            created = true;
            var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(adminOptions.ConnectionString)
            { Database = databaseName }.ConnectionString).Options;
            var cloud = Guid.NewGuid();
            var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
            var app = Guid.NewGuid().ToString("D");
            var principal = new PrincipalId(Ulid.NewUlid());
            var device = new DeviceId(Ulid.NewUlid());
            var now = DateTimeOffset.UtcNow;
            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
                new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
                new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
            };
            await using (var setup = new OpenConnectDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, principal, device,
                    DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
            }
            var protection = new EphemeralDataProtectionProvider();
            await using var firstDb = new OpenConnectDbContext(options);
            await using var secondDb = new OpenConnectDbContext(options);
            var first = new ProductionMessagingPushRegistrationStore(firstDb, new HttpContextAccessor { HttpContext = context }, protection, TimeProvider.System);
            var second = new ProductionMessagingPushRegistrationStore(secondDb, new HttpContextAccessor { HttpContext = context }, protection, TimeProvider.System);
            await Task.WhenAll(first.RegisterAsync(tenant, app, principal, device, PushProviderKind.Fcm, "one", true).AsTask(),
                second.RegisterAsync(tenant, app, principal, device, PushProviderKind.Fcm, "two", true).AsTask());
            await using var verify = new OpenConnectDbContext(options);
            var records = await verify.MessagingPushRegistrations.AsNoTracking().ToListAsync();
            Assert.Single(records, item => item.Status == nameof(PushRegistrationStatus.Active));
            Assert.Single(records, item => item.Status == nameof(PushRegistrationStatus.Revoked));
        }
        finally
        {
            if (created)
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\"", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task PushRegistrationsRequireConsentAndVerifiedDeviceAndProtectStoredHandle()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var devices = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var record = new DeviceRecord(tenant, app, principal, device, DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now);
        await devices.UpsertDeviceAsync(record);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        var protection = new EphemeralDataProtectionProvider();
        var store = new ProductionMessagingPushRegistrationStore(db, new HttpContextAccessor { HttpContext = context }, protection, TimeProvider.System);
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await store.RegisterAsync(tenant, app, principal, device, PushProviderKind.Fcm, "handle-one", false));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await store.RegisterAsync(tenant, Guid.NewGuid().ToString("D"), principal, device, PushProviderKind.Fcm, "handle-one", true));
        await store.RegisterAsync(tenant, app, principal, device, PushProviderKind.Fcm, "handle-one", true);
        await store.RegisterAsync(tenant, app, principal, device, PushProviderKind.Fcm, "handle-two", true);
        var rows = await db.MessagingPushRegistrations.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        var active = Assert.Single(rows, item => item.Status == nameof(PushRegistrationStatus.Active));
        Assert.DoesNotContain("handle-two", active.ProtectedTokenHandle);
        var protector = protection.CreateProtector("OpenConnect.Messaging.PushRegistration.v1", tenant.Value.ToString(), app,
            principal.Value.ToString(), device.Value.ToString(), PushProviderKind.Fcm.ToString());
        Assert.Equal("handle-two", protector.Unprotect(active.ProtectedTokenHandle));
        Assert.False(await store.RevokeAsync(CloudTenantIdentity.ToHostTenantId(Guid.NewGuid()), principal, device));
        Assert.False(await store.RevokeAsync(tenant, principal, device, PushProviderKind.WebPush));
        Assert.True(await store.RevokeAsync(tenant, principal, device));
        Assert.False(await store.RevokeAsync(tenant, principal, device));
        await devices.UpsertDeviceAsync(record with { Status = DeviceStatus.Revoked, RevokedAt = now });
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await store.RegisterAsync(tenant, app, principal, device, PushProviderKind.Fcm, "handle-three", true));
    }
}
