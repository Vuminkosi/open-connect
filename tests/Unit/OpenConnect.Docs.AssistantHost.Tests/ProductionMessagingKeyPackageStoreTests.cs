using System.Security.Claims;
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

public sealed class ProductionMessagingKeyPackageStoreTests
{
    [ApplicationMigrationPostgresFact]
    public async Task ConcurrentPostgresConsumersCannotReceiveTheSamePackage()
    {
        var adminOptions = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")) { Pooling = false };
        var databaseName = "oc_key_package_test_" + Guid.NewGuid().ToString("N");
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
            var owner = new PrincipalId(Ulid.NewUlid());
            var device = new DeviceId(Ulid.NewUlid());
            var now = DateTimeOffset.UtcNow;
            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
                new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, owner.Value.ToString()),
                new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
            };
            await using (var setup = new OpenConnectDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, owner, device,
                    DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
                var store = new ProductionMessagingKeyPackageStore(setup, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
                await store.PublishAsync(new DeviceKeyPackage(tenant, new KeyPackageId(Ulid.NewUlid()), owner, null, device, "protocol", "cHVibGlj", now, now.AddMinutes(5)));
            }
            await using var firstDb = new OpenConnectDbContext(options);
            await using var secondDb = new OpenConnectDbContext(options);
            var first = new ProductionMessagingKeyPackageStore(firstDb, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
            var second = new ProductionMessagingKeyPackageStore(secondDb, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
            var results = await Task.WhenAll(first.ConsumeOneAsync(tenant, owner, null, device).AsTask(), second.ConsumeOneAsync(tenant, owner, null, device).AsTask());
            Assert.Single(results, result => result is not null);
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
    public async Task PackagesAreBoundToApplicationOwnerAndVerifiedDeviceAndConsumedOnce()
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
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName));
        var store = new ProductionMessagingKeyPackageStore(db, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
        var package = new DeviceKeyPackage(tenant, new KeyPackageId(Ulid.NewUlid()), principal, null, device, "protocol", "cHVibGlj", now, now.AddMinutes(5));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await store.PublishAsync(package with { OwnerPrincipalId = new PrincipalId(Ulid.NewUlid()) }));
        await store.PublishAsync(package);
        var identity = (ClaimsIdentity)context.User.Identity!;
        identity.RemoveClaim(identity.FindFirst("application_id")!);
        identity.AddClaim(new Claim("application_id", Guid.NewGuid().ToString("D")));
        Assert.Null(await store.ConsumeOneAsync(tenant, principal, null, device));
        identity.RemoveClaim(identity.FindFirst("application_id")!);
        identity.AddClaim(new Claim("application_id", app));
        Assert.Null(await store.ConsumeOneAsync(tenant, new PrincipalId(Ulid.NewUlid()), null, device));
        Assert.Null(await store.ConsumeOneAsync(CloudTenantIdentity.ToHostTenantId(Guid.NewGuid()), principal, null, device));
        Assert.Null(await store.ConsumeOneAsync(tenant, principal, null, new DeviceId(Ulid.NewUlid())));
        var consumed = await store.ConsumeOneAsync(tenant, principal, null, device);
        Assert.Equal(package.KeyPackageId, consumed?.KeyPackageId);
        Assert.True(consumed?.Consumed);
        Assert.Null(await store.ConsumeOneAsync(tenant, principal, null, device));
        var next = package with { KeyPackageId = new KeyPackageId(Ulid.NewUlid()) };
        await store.PublishAsync(next);
        await devices.UpsertDeviceAsync(record with { Status = DeviceStatus.Revoked, RevokedAt = now });
        Assert.Null(await store.ConsumeOneAsync(tenant, principal, null, device));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await store.PublishAsync(package with { KeyPackageId = new KeyPackageId(Ulid.NewUlid()) }));
    }
}
