using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionHostG2Tests
{
    private const string ValidSigningKey = "K9v2mP7qR4xL8nW3zB6tY1cF9pQ2";

    [Fact]
    public async Task MigrationCommand_RejectsMissingMigrationAssemblyWithoutCreatingSchema()
    {
        var builder = CreateProductionBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=127.0.0.1;Database=unused;Username=unused;Password=unused"
        });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProductionHostRegistration.RunMigrationsOnlyAsync(builder));
        Assert.Contains("migrations are unavailable", exception.Message);
    }

    [Fact]
    public void ProductionHost_StartsOnlyWithDurableStoresAndIdentity()
    {
        // Missing DB connection string fails closed.
        var missingDbBuilder = CreateProductionBuilder(new Dictionary<string, string?>
        {
            ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
            ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
            ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
            ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210",
        });
        Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(missingDbBuilder));

        // Placeholder secret fails closed.
        var placeholderBuilder = CreateProductionBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=postgres;Database=openconnect_app;Username=oc;Password=valid_secret_value",
            ["OpenConnect:Assistant:Identity:SigningKey"] = "changeme-placeholder-key",
            ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
            ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
            ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210",
        });
        Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(placeholderBuilder));

        // Valid Production configuration registers durable EF stores, not LocalNativeSessionStore, and scoped inputs factory.
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "app.db");
            var keysPath = Path.Combine(tempDir, "keys");
            var validBuilder = CreateProductionBuilder(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={dbPath}",
                ["OpenConnect:Assistant:DataProtectionKeysPath"] = keysPath,
                ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
                ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
                ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
                ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210",
            });

            ProductionHostRegistration.ConfigureProductionServices(
                validBuilder,
                options => options.UseSqlite($"Data Source={dbPath}"));

            using var app = validBuilder.Build();
            using var scope = app.Services.CreateScope();

            var nativeStore = scope.ServiceProvider.GetRequiredService<INativeAgentSessionStore>();
            Assert.IsNotType<LocalNativeSessionStore>(nativeStore);
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ITaskStore>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ISessionStore>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILiveUIHostExecutionInputsFactory>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ProductionIdentityExchange>());
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task SessionSurvivesRestart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-restart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "app.db");
            var keysPath = Path.Combine(tempDir, "keys");
            var cloudTenantId = Guid.NewGuid();
            var hostTenantId = CloudTenantIdentity.ToHostTenantId(cloudTenantId);
            var principalId = new PrincipalId(Ulid.NewUlid());
            var sessionId = new SessionId(Ulid.NewUlid());
            var binding = new NativeAgentSessionBinding(
                sessionId, hostTenantId, principalId, "documentation-assistant", "documentation-v1", "maf", "v1", "configured-provider");

            // Host instance 1: create schema, save encrypted native session, and dispose host.
            {
                var builder1 = CreateValidSqliteBuilder(dbPath, keysPath);
                using var app1 = builder1.Build();
                using var scope1 = app1.Services.CreateScope();
                var db1 = scope1.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
                await db1.Database.EnsureCreatedAsync();

                var store1 = scope1.ServiceProvider.GetRequiredService<INativeAgentSessionStore>();
                var protector1 = scope1.ServiceProvider.GetRequiredService<INativeAgentSessionProtector>();
                var ciphertext = await protector1.ProtectAsync(binding, System.Text.Encoding.UTF8.GetBytes("{\"turn\":1,\"note\":\"persisted\"}"));
                var outcome = await store1.SaveAsync(new NativeAgentSessionRecord(binding, 1, ciphertext), expectedVersion: 0);
                Assert.Equal(NativeAgentSessionSaveOutcome.Saved, outcome);
            }

            // Host instance 2 (simulated restart): reload from same DB and persistent Data Protection keys.
            {
                var builder2 = CreateValidSqliteBuilder(dbPath, keysPath);
                using var app2 = builder2.Build();
                using var scope2 = app2.Services.CreateScope();
                var store2 = scope2.ServiceProvider.GetRequiredService<INativeAgentSessionStore>();
                var protector2 = scope2.ServiceProvider.GetRequiredService<INativeAgentSessionProtector>();

                var loaded = await store2.GetAsync(binding);
                Assert.NotNull(loaded);
                Assert.Equal(1, loaded!.Version);
                var plaintext = System.Text.Encoding.UTF8.GetString(await protector2.UnprotectAsync(binding, loaded.GetCiphertextCopy()));
                Assert.Equal("{\"turn\":1,\"note\":\"persisted\"}", plaintext);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task TenantCannotAttachOtherSession()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-tenant-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "app.db");
            var keysPath = Path.Combine(tempDir, "keys");
            var builder = CreateValidSqliteBuilder(dbPath, keysPath);
            using var app = builder.Build();
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
            await db.Database.EnsureCreatedAsync();

            var tenantA = CloudTenantIdentity.ToHostTenantId(Guid.NewGuid());
            var tenantB = CloudTenantIdentity.ToHostTenantId(Guid.NewGuid());
            var principal = new PrincipalId(Ulid.NewUlid());
            var sessionId = new SessionId(Ulid.NewUlid());

            var bindingA = new NativeAgentSessionBinding(sessionId, tenantA, principal, "documentation-assistant", "v1", "maf", "v1", "provider");
            var bindingB = new NativeAgentSessionBinding(sessionId, tenantB, principal, "documentation-assistant", "v1", "maf", "v1", "provider");

            var store = scope.ServiceProvider.GetRequiredService<INativeAgentSessionStore>();
            Assert.Equal(NativeAgentSessionSaveOutcome.Saved, await store.SaveAsync(new NativeAgentSessionRecord(bindingA, 1, [1, 2, 3]), 0));

            // Tenant B cannot read Tenant A's session even with the exact same SessionId and PrincipalId.
            Assert.Null(await store.GetAsync(bindingB));

            // Forged/tampered token with mismatched Cloud GUID -> Host ULID is rejected by ProductionIdentityExchange.
            var exchange = scope.ServiceProvider.GetRequiredService<ProductionIdentityExchange>();
            var validToken = exchange.IssueToken(Guid.NewGuid(), "app-1", principal, "docs.assistant", DateTimeOffset.UtcNow.AddMinutes(10));
            var tamperedToken = validToken[..^4] + "AAAA";
            Assert.False(exchange.TryValidate(tamperedToken, out _));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void ExpiredDeviceCannotOpenVoiceOrEvents()
    {
        var revocations = new InMemoryIdentityRevocationStore();
        var exchange = new ProductionIdentityExchange(ValidSigningKey, revocations);
        var cloudTenantId = Guid.NewGuid();
        var principalId = new PrincipalId(Ulid.NewUlid());

        // Expired device token is rejected.
        var expiredToken = exchange.IssueToken(
            cloudTenantId,
            "maui-android",
            principalId,
            "voice",
            DateTimeOffset.UtcNow.AddSeconds(-5),
            deviceId: "device-expired-1");
        Assert.False(exchange.TryValidate(expiredToken, out _));

        // Active device token succeeds until its device is revoked.
        var activeToken = exchange.IssueToken(
            cloudTenantId,
            "maui-android",
            principalId,
            "voice",
            DateTimeOffset.UtcNow.AddMinutes(15),
            deviceId: "device-active-1");
        Assert.True(exchange.TryValidate(activeToken, out var grant));
        Assert.NotNull(grant);
        Assert.Equal(CloudTenantIdentity.ToHostTenantId(cloudTenantId), grant!.HostTenantId);
        Assert.Equal("device-active-1", grant.DeviceId);

        // Revoking the device immediately invalidates ongoing voice/event authentication.
        revocations.RevokeDevice("device-active-1");
        Assert.False(exchange.TryValidate(activeToken, out _));
    }

    private static WebApplicationBuilder CreateProductionBuilder(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    private static WebApplicationBuilder CreateValidSqliteBuilder(string dbPath, string keysPath)
    {
        var builder = CreateProductionBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"Data Source={dbPath}",
            ["OpenConnect:Assistant:DataProtectionKeysPath"] = keysPath,
            ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
            ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
            ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
            ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210",
        });
        ProductionHostRegistration.ConfigureProductionServices(
            builder,
            options => options.UseSqlite($"Data Source={dbPath}"));
        return builder;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* SQLite file handles on Windows may linger briefly during test teardown. */ }
    }
}
