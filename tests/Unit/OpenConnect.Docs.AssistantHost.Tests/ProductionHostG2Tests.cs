using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Core.Messaging;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Docs.Cloud;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionHostG2Tests
{
    private const string ValidSigningKey = "K9v2mP7qR4xL8nW3zB6tY1cF9pQ2aH8s";

    [Fact]
    public void ReplayCursorKeyIsOptionalUntilProvisionedAndInvalidKeysFailClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), "openconnect-cursor-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(ProductionHostRegistration.LoadReplayCursorKey(path, required: false));
            Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.LoadReplayCursorKey(path, required: true));
            File.WriteAllText(path, new string('A', 43));
            Assert.Equal(System.Text.Encoding.ASCII.GetBytes(new string('A', 43)),
                ProductionHostRegistration.LoadReplayCursorKey(path, required: true));
            File.WriteAllText(path, "invalid");
            Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.LoadReplayCursorKey(path, required: false));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AttachmentTransportRequiresTlsAndASeparateScopedIdentity()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"oc-attachment-transport-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var (pfx, password) = EnsureTestCertificate(directory);
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(pfx, File.ReadAllText(password), X509KeyStorageFlags.Exportable);
            using var key = certificate.GetRSAPrivateKey()!;
            var certFile = Path.Combine(directory, "client.crt");
            var keyFile = Path.Combine(directory, "client.key");
            var caFile = Path.Combine(directory, "ca.crt");
            File.WriteAllText(certFile, certificate.ExportCertificatePem());
            File.WriteAllText(caFile, certificate.ExportCertificatePem());
            File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
            var config = new ConfigurationManager();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workers:MutualTls:Enabled"] = "true",
                ["Workers:MutualTls:ClientCertificatePath"] = certFile,
                ["Workers:MutualTls:ClientKeyPath"] = keyFile,
                ["Workers:MutualTls:ServerCaPath"] = caFile,
                ["OpenConnect:Storage:Minio:Endpoint"] = "https://worker-tls:9443",
                ["OpenConnect:Storage:Minio:AccessKey"] = "document-access",
                ["OpenConnect:Storage:Minio:SecretKey"] = "document-secret",
                ["OpenConnect:Messaging:Attachments:Minio:AccessKey"] = "attachment-access",
                ["OpenConnect:Messaging:Attachments:Minio:SecretKey"] = "attachment-secret",
                ["OpenConnect:Messaging:Attachments:Bucket"] = "messaging-attachments"
            });
            using var tls = new SecurityWorkerMtlsTransport(config, "Workers:MutualTls");
            using (var valid = new ProductionAttachmentTransport(config, tls))
                Assert.NotNull(valid.Store);
            config["OpenConnect:Storage:Minio:Endpoint"] = "http://worker-tls:9443";
            Assert.Throws<InvalidOperationException>(() => new ProductionAttachmentTransport(config, tls));
            config["OpenConnect:Storage:Minio:Endpoint"] = "https://worker-tls:9443";
            config["OpenConnect:Messaging:Attachments:Minio:AccessKey"] = "document-access";
            Assert.Throws<InvalidOperationException>(() => new ProductionAttachmentTransport(config, tls));
            config["OpenConnect:Messaging:Attachments:Minio:AccessKey"] = "attachment-access";
            config["OpenConnect:Storage:Minio:ResultsBucket"] = "messaging-attachments";
            Assert.Throws<InvalidOperationException>(() => new ProductionAttachmentTransport(config, tls));
        }
        finally { TryDeleteDirectory(directory); }
    }

    [Fact]
    public void EnrollmentReadinessRequiresApplicationBindingAuthorizerAndCrypto()
    {
        using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite("Data Source=:memory:").Options);
        var values = new Dictionary<Type, object>
        {
            [typeof(IOptions<MessagingHostingOptions>)] = Options.Create(new MessagingHostingOptions { Enabled = true }),
            [typeof(IDeviceEnrollmentStore)] = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db),
            [typeof(IMobileTokenIssuer)] = System.Reflection.DispatchProxy.Create<IMobileTokenIssuer, ReadinessProxy>(),
            [typeof(IDeviceEnrollmentCoordinator)] = System.Reflection.DispatchProxy.Create<IDeviceEnrollmentCoordinator, ReadinessProxy>(),
        };
        var provider = new ReadinessServices(values);
        Assert.False(ProductionReadiness.HasEnrollmentServices(provider));
        ((IOptions<MessagingHostingOptions>)values[typeof(IOptions<MessagingHostingOptions>)]).Value.UseAuthenticatedApplicationId = true;
        Assert.False(ProductionReadiness.HasEnrollmentServices(provider));
        values[typeof(IDeviceEnrollmentAuthorizer)] = System.Reflection.DispatchProxy.Create<IDeviceEnrollmentAuthorizer, ReadinessProxy>();
        Assert.False(ProductionReadiness.HasEnrollmentServices(provider));
        values[typeof(IMessagingCryptoProvider)] = System.Reflection.DispatchProxy.Create<IMessagingCryptoProvider, ReadinessProxy>();
        Assert.False(ProductionReadiness.HasEnrollmentServices(provider));
    }

    public class ReadinessProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }

    private sealed class ReadinessServices(Dictionary<Type, object> values) : IServiceProvider
    {
        public object? GetService(Type serviceType) => values.GetValueOrDefault(serviceType);
    }

    [Fact]
    public async Task ProductionReadiness_ReportsMissingIdentityPrerequisitesWithoutAuthorizing()
    {
        using var missing = new ServiceCollection().BuildServiceProvider();
        Assert.Equal("identity_revocation_unavailable", await ProductionReadiness.GetFailureReasonAsync(missing, CancellationToken.None));
        Assert.False(await ProductionReadiness.IsReadyAsync(missing, CancellationToken.None));

        var services = new ServiceCollection();
        services.AddSingleton<IIdentityRevocationStore, SharedReadinessRevocations>();
        using var noGrantAuthority = services.BuildServiceProvider();
        Assert.Equal("grant_authority_unavailable", await ProductionReadiness.GetFailureReasonAsync(noGrantAuthority, CancellationToken.None));
        Assert.False(await ProductionReadiness.IsReadyAsync(noGrantAuthority, CancellationToken.None));
    }

    private sealed class SharedReadinessRevocations : ISharedIdentityRevocationStore
    {
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => false;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) { }
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) { }
    }

    [Fact]
    public async Task ProductionReadiness_RequiresActualReasoningClientToReportReady()
    {
        var services = new ServiceCollection();
        var client = new ReasoningClient();
        services.AddSingleton<IDocumentationTaskChatProvider>(client);
        using var provider = services.BuildServiceProvider();

        Assert.False(await ProductionReadiness.IsReasoningReadyAsync(provider, CancellationToken.None));
        client.Ready = true;
        Assert.True(await ProductionReadiness.IsReasoningReadyAsync(provider, CancellationToken.None));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ProductionReadiness.IsReasoningReadyAsync(provider, canceled.Token));
    }

    [Fact]
    public async Task ProductionReadiness_RequiresLiveGrantAuthorityProbe()
    {
        var authority = new ReadinessGrantAuthority();
        using var services = new ServiceCollection().AddSingleton<IProductionGrantAuthority>(authority).BuildServiceProvider();
        Assert.False(await ProductionReadiness.IsGrantAuthorityReadyAsync(services, default));
        authority.Ready = true;
        Assert.True(await ProductionReadiness.IsGrantAuthorityReadyAsync(services, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ProductionReadiness.IsGrantAuthorityReadyAsync(services, canceled.Token));
    }

    private sealed class ReadinessGrantAuthority : IProductionGrantAuthority
    {
        public bool Ready { get; set; }
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Ready); }
        public ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, Microsoft.AspNetCore.Http.HttpContext context, CancellationToken cancellationToken) => ValueTask.FromResult(false);
        public ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    private sealed class ReasoningClient : IProductionTaskChatProvider
    {
        public bool Ready { get; set; }
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Ready);
        }
        public ValueTask<IChatClient> CreateAsync(HostTaskExecution task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public void ProductionReadiness_RequiresMessagingToBeEnabled()
    {
        using var missing = new ServiceCollection().BuildServiceProvider();
        Assert.False(ProductionReadiness.IsMessagingEnabled(missing));

        var services = new ServiceCollection();
        services.AddOptions<MessagingHostingOptions>();
        using var disabled = services.BuildServiceProvider();
        Assert.False(ProductionReadiness.IsMessagingEnabled(disabled));

        services.Configure<MessagingHostingOptions>(options => options.Enabled = true);
        using var enabled = services.BuildServiceProvider();
        Assert.True(ProductionReadiness.IsMessagingEnabled(enabled));
        Assert.False(ProductionReadiness.HasMessagingServices(enabled));
    }

    [Fact]
    public async Task ProductionReadiness_RejectsProcessLocalRevocationEvenWhenDatabaseIsReachable()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton<IIdentityRevocationStore, InMemoryIdentityRevocationStore>();
        services.AddDbContext<OpenConnectDbContext>(options => options.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
            await db.Database.EnsureCreatedAsync();
            Assert.True(await db.Database.CanConnectAsync());
        }
        Assert.False(await ProductionReadiness.IsReadyAsync(provider, CancellationToken.None));
    }

    [Fact]
    public void ProductionHost_RequiresSeparateIdentityKeyInsteadOfWorkerFallback()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=database;Database=app;Username=app;Password=valid-password",
            ["OPENCONNECT_WORKER_SIGNING_KEY"] = ValidSigningKey
        };
        var missing = Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(CreateProductionBuilder(settings)));
        Assert.Contains("identity signing key", missing.Message);
        settings["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey;
        var reused = Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(CreateProductionBuilder(settings)));
        Assert.Contains("identity signing key", reused.Message);
        settings["OpenConnect:Assistant:Identity:SigningKey"] = "short-but-non-placeholder";
        var weak = Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(CreateProductionBuilder(settings)));
        Assert.Contains("identity signing key", weak.Message);
    }

    [Fact]
    public void ProductionHost_ReadsIdentityKeyFromProtectedFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, ValidSigningKey);
            var builder = CreateProductionBuilder(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=database;Database=app;Username=app;Password=valid-password",
                ["OPENCONNECT_WORKER_SIGNING_KEY"] = "different-worker-signing-key-123456",
                ["OpenConnect:Assistant:Identity:SigningKeyFile"] = path,
                ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
                ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
                ["OpenConnect:Assistant:Model:ApiKey"] = "model-key-9876543210"
            });
            var error = Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(builder));
            Assert.Contains("key protection certificate", error.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ProductionHost_DoesNotReadProviderKeyForCloudReasoning()
    {
        var path = Path.GetTempFileName();
        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=database;Database=app;Username=app;Password=valid-password",
                ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
                ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
                ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
                ["OpenConnect:Assistant:Model:ApiKey"] = "valid-fallback-key-9876543210",
                ["OpenConnect:Assistant:Model:ApiKeyFile"] = path,
            };
            File.WriteAllText(path, "bad key\n");
            File.Delete(path);
            var result = Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(CreateProductionBuilder(settings)));
            Assert.Contains("key protection certificate", result.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ProductionHost_RejectsMissingKeyProtectionCertificate()
    {
        var builder = CreateProductionBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=database;Database=app;Username=app;Password=valid-password",
            ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
            ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
            ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
            ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210"
        });
        var error = Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ConfigureProductionServices(builder));
        Assert.Contains("key protection certificate", error.Message);
    }

    [Fact]
    public void ApplicationMigration_IsDiscoverableAndMatchesTheCurrentModel()
    {
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=unused;Username=unused;Password=unused",
                npgsql => npgsql.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName))
            .Options;
        using var db = new OpenConnectDbContext(options);
        var migrations = db.Database.GetMigrations().ToArray();
        Assert.Equal(8, migrations.Length);
        Assert.Contains("20261130222044_BindMessagingAttachmentReservation", migrations);
        Assert.Contains("20261130235535_AddMessagingReplayJournal", migrations);
        Assert.Contains("20261201013444_AddMessagingReplayAudience", migrations);
        Assert.Contains("20261201024831_MarkReplayJournalCoverage", migrations);
        Assert.Contains("20261214091323_AddMetering", migrations);
        Assert.False(db.Database.HasPendingModelChanges());
        var sql = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("CREATE TABLE openconnect.\"Events\"", sql);
        Assert.Contains("CREATE TABLE openconnect.\"UsageLedger\"", sql);
        Assert.Contains("CREATE TABLE openconnect.\"BudgetAccounts\"", sql);
        Assert.Contains("CREATE TABLE openconnect.\"BudgetReservations\"", sql);
        Assert.Contains("\"ReservationPrincipalId\"", sql);
        Assert.Contains("__EFMigrationsHistory", sql);
    }

    [Fact]
    public async Task ProductionHost_StartsOnlyWithDurableStoresAndIdentity()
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
            var (certificatePath, passwordPath) = EnsureTestCertificate(tempDir);
            var authorityPath = Path.Combine(tempDir, "authority.pem");
            var workerCertificatePath = Path.Combine(tempDir, "worker-client.crt");
            var workerKeyPath = Path.Combine(tempDir, "worker-client.key");
            var replayKeyPath = Path.Combine(tempDir, "replay-cursor-key");
            File.WriteAllText(replayKeyPath, new string('B', 43));
            var certificatePassword = File.ReadAllText(passwordPath);
            using (var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath, certificatePassword, X509KeyStorageFlags.Exportable))
            {
                var pem = certificate.ExportCertificatePem();
                File.WriteAllText(authorityPath, pem);
                File.WriteAllText(workerCertificatePath, pem);
                using var key = certificate.GetRSAPrivateKey()!;
                File.WriteAllText(workerKeyPath, key.ExportPkcs8PrivateKeyPem());
            }
            var validBuilder = CreateProductionBuilder(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={dbPath}",
                ["OpenConnect:Assistant:DataProtectionKeysPath"] = keysPath,
                ["OpenConnect:Assistant:DataProtectionCertificatePath"] = certificatePath,
                ["OpenConnect:Assistant:DataProtectionCertificatePasswordFile"] = passwordPath,
                ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
                ["OpenConnect:Messaging:ReplayCursorKeyFile"] = replayKeyPath,
                ["OpenConnect:Cloud:AuthorityOrigin"] = "https://cloud.example.test/",
                ["OpenConnect:Cloud:AuthorityServerCaPath"] = authorityPath,
                ["OpenConnect:CloudPrivacy:CertificatePath"] = certificatePath,
                ["OpenConnect:CloudPrivacy:CertificatePassword"] = certificatePassword,
                ["OpenConnect:Assistant:Forwarding:TrustedProxyAddress"] = "172.30.41.10",
                ["OpenConnect:Assistant:Forwarding:PublicHost"] = "beta.example.test",
                ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
                ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
                ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210",
                // Messaging is opt-in; this test exercises the full messaging readiness path.
                ["OpenConnect:Messaging:Enabled"] = "true",
                ["OPENCONNECT_WORKER_TOKEN"] = "messaging-worker-token",
                ["OPENCONNECT_WORKER_SIGNING_KEY"] = new string('a', 64),
                ["Workers:MutualTls:Enabled"] = "true",
                ["Workers:MutualTls:ClientCertificatePath"] = workerCertificatePath,
                ["Workers:MutualTls:ClientKeyPath"] = workerKeyPath,
                ["Workers:MutualTls:ServerCaPath"] = authorityPath,
                ["Workers:IMessaging:Endpoint"] = "https://worker.example.test/",
                ["OpenConnect:Storage:Minio:Endpoint"] = "https://worker-tls:9443",
                ["OpenConnect:Storage:Minio:AccessKey"] = "document-access",
                ["OpenConnect:Storage:Minio:SecretKey"] = "document-secret",
                ["OpenConnect:Messaging:Attachments:Minio:AccessKey"] = "attachment-access",
                ["OpenConnect:Messaging:Attachments:Minio:SecretKey"] = "attachment-secret",
                ["OpenConnect:Messaging:Attachments:Bucket"] = "messaging-attachments",
            });

            ProductionHostRegistration.ConfigureProductionServices(
                validBuilder,
                options => options.UseSqlite($"Data Source={dbPath}"));
            // Program.cs registers the worker mTLS transport before configuring the production host;
            // mirror that so full messaging readiness can be evaluated.
            validBuilder.Services.AddSingleton(_ =>
                new SecurityWorkerMtlsTransport(validBuilder.Configuration, "Workers:MutualTls"));

            Assert.Contains(validBuilder.Services, descriptor => descriptor.ServiceType == typeof(IMobileTokenIssuer) &&
                descriptor.ImplementationType == typeof(ProductionMobileTokenIssuer) && descriptor.Lifetime == ServiceLifetime.Scoped);
            Assert.Contains(validBuilder.Services, descriptor => descriptor.ServiceType == typeof(IDeviceEnrollmentCoordinator) &&
                descriptor.ImplementationType == typeof(ProductionAtomicEnrollmentCoordinator) && descriptor.Lifetime == ServiceLifetime.Scoped);
            Assert.Contains(validBuilder.Services, descriptor => descriptor.ServiceType == typeof(IMessagingWorkerClient) &&
                descriptor.ImplementationFactory is not null && descriptor.Lifetime == ServiceLifetime.Singleton);
            Assert.Contains(validBuilder.Services, descriptor => descriptor.ServiceType == typeof(IMessagingAttachmentStore) &&
                descriptor.ImplementationFactory is not null && descriptor.Lifetime == ServiceLifetime.Scoped);

            using var app = validBuilder.Build();
            using var scope = app.Services.CreateScope();

            var nativeStore = scope.ServiceProvider.GetRequiredService<INativeAgentSessionStore>();
            Assert.IsNotType<LocalNativeSessionStore>(nativeStore);
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ITaskStore>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ISessionStore>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILiveUIHostExecutionInputsFactory>());
            Assert.IsType<ProductionTaskAuthorizer>(scope.ServiceProvider.GetRequiredService<IHostTaskExecutionAuthorizer>());
            Assert.False(await ProductionReadiness.IsReasoningReadyAsync(scope.ServiceProvider, CancellationToken.None));
            var revocations = scope.ServiceProvider.GetRequiredService<IIdentityRevocationStore>();
            Assert.IsType<EfIdentityRevocationStore>(revocations);
            Assert.True(scope.ServiceProvider.GetRequiredService<ProductionIdentityExchange>().UsesRevocationStore(revocations));
            Assert.Equal("grant_authority_unavailable", await ProductionReadiness.GetFailureReasonAsync(scope.ServiceProvider, CancellationToken.None));
            Assert.IsAssignableFrom<IAtomicDeviceRevocationStore>(scope.ServiceProvider.GetRequiredService<IDeviceEnrollmentStore>());
            Assert.IsType<ProductionMobileTokenIssuer>(scope.ServiceProvider.GetRequiredService<IMobileTokenIssuer>());
            Assert.IsType<ProductionAtomicEnrollmentCoordinator>(scope.ServiceProvider.GetRequiredService<IDeviceEnrollmentCoordinator>());
            Assert.IsType<ProductionMessagingAuthorizer>(scope.ServiceProvider.GetRequiredService<IMessagingAuthorizer>());
            Assert.IsType<ProductionMessagingRecipientResolver>(scope.ServiceProvider.GetRequiredService<IMessagingRecipientResolver>());
            Assert.IsType<ConversationCoordinator>(scope.ServiceProvider.GetRequiredService<IMessagingCoordinator>());
            Assert.IsType<ProductionMessagingRealtimeCredentialValidator>(scope.ServiceProvider.GetRequiredService<IMessagingRealtimeCredentialValidator>());
            Assert.IsType<ProductionMessagingKeyPackageStore>(scope.ServiceProvider.GetRequiredService<IMessagingKeyPackageStore>());
            Assert.IsType<ProductionMessagingPushRegistrationStore>(scope.ServiceProvider.GetRequiredService<IMessagingPushRegistrationStore>());
            Assert.IsType<ProductionMessagingHistoryStore>(scope.ServiceProvider.GetRequiredService<IMessagingEventReplayStore>());
            Assert.IsType<MessagingRealtimeHub>(scope.ServiceProvider.GetRequiredService<IMessagingRealtimeHub>());
            Assert.False(ProductionReadiness.IsMessagingDeliveryReady(scope.ServiceProvider));
            Assert.IsType<ProductionAttachmentReservationStore>(scope.ServiceProvider.GetRequiredService<IMessagingAttachmentReservationStore>());
            Assert.True(scope.ServiceProvider.GetRequiredService<IOptions<MessagingHostingOptions>>().Value.RequireRealtimeCredentialValidation);
            Assert.Equal(System.Text.Encoding.ASCII.GetBytes(new string('B', 43)),
                scope.ServiceProvider.GetRequiredService<IOptions<MessagingHostingOptions>>().Value.CursorSigningKey);
            Assert.Same(scope.ServiceProvider.GetRequiredService<CloudProductionGrantAuthority>(),
                scope.ServiceProvider.GetRequiredService<IProductionGrantAuthority>());
            Assert.True(ProductionReadiness.HasEnrollmentServices(scope.ServiceProvider));
            // Full messaging readiness is still false without a registered composite replay store.
            Assert.False(ProductionReadiness.HasMessagingServices(scope.ServiceProvider));
            var forwarded = scope.ServiceProvider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
            Assert.Contains(IPAddress.Parse("172.30.41.10"), forwarded.KnownProxies);
            Assert.Contains("beta.example.test", forwarded.AllowedHosts);
            Assert.Equal(1, forwarded.ForwardLimit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task ProductionHost_DisablesMessagingHostingByDefaultSoGatewayIsReady()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-messaging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var builder = CreateValidSqliteBuilder(
                Path.Combine(tempDir, "app.db"), Path.Combine(tempDir, "keys"));
            // Satisfy the unconditional gates so readiness reaches the conditional messaging block;
            // the reasoning stub is deliberately not ready to prove execution continued past messaging.
            builder.Services.AddScoped<IProductionGrantAuthority>(_ => new ReadinessGrantAuthority { Ready = true });
            builder.Services.AddScoped<IDocumentationTaskChatProvider>(_ => new ReasoningClient());

            using var app = builder.Build();
            using var scope = app.Services.CreateScope();

            var options = scope.ServiceProvider.GetRequiredService<IOptions<MessagingHostingOptions>>().Value;
            Assert.False(options.Enabled);
            // Existing production messaging settings remain intact and are not relaxed by configuration.
            Assert.True(options.UseAuthenticatedApplicationId);
            Assert.True(options.RequireRealtimeCredentialValidation);
            Assert.False(ProductionReadiness.IsMessagingEnabled(scope.ServiceProvider));

            // Reaching the reasoning gate proves the enrollment and messaging gates were skipped
            // instead of reporting device_enrollment_unavailable or messaging_services_unavailable.
            Assert.Equal("reasoning_unavailable",
                await ProductionReadiness.GetFailureReasonAsync(scope.ServiceProvider, CancellationToken.None));
        }
        finally { TryDeleteDirectory(tempDir); }
    }

    [Fact]
    public async Task ProductionReadiness_IsReadyWhenMessagingIsDisabled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-ready-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "app.db");
            var builder = CreateValidSqliteBuilder(
                dbPath, Path.Combine(tempDir, "keys"),
                configureDatabase: options => options.UseSqlite(
                    $"Data Source={dbPath}",
                    sqlite => sqlite.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)));
            // Stub the non-messaging gates; messaging stays at its disabled default.
            builder.Services.AddScoped<IProductionGrantAuthority>(_ => new ReadinessGrantAuthority { Ready = true });
            builder.Services.AddScoped<IDocumentationTaskChatProvider>(_ => new ReasoningClient { Ready = true });

            using var app = builder.Build();
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
            await db.Database.EnsureCreatedAsync();
            await RecordModelMigrationsAsync(db);

            Assert.False(ProductionReadiness.IsMessagingEnabled(scope.ServiceProvider));
            Assert.Null(await ProductionReadiness.GetFailureReasonAsync(scope.ServiceProvider, CancellationToken.None));
            Assert.True(await ProductionReadiness.IsReadyAsync(scope.ServiceProvider, CancellationToken.None));
        }
        finally { TryDeleteDirectory(tempDir); }
    }

    [Fact]
    public async Task ProductionReadiness_RequiresCompleteMessagingServicesWhenMessagingIsEnabled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-enabled-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var (certificatePath, passwordPath) = EnsureTestCertificate(tempDir);
            var certificatePassword = File.ReadAllText(passwordPath);
            var builder = CreateValidSqliteBuilder(
                Path.Combine(tempDir, "app.db"), Path.Combine(tempDir, "keys"),
                certificatePath, passwordPath);
            builder.Configuration["OpenConnect:Messaging:Enabled"] = "true";
            ConfigureCloudEnrollmentAuthority(builder, tempDir, certificatePath, certificatePassword);
            ConfigureMessagingWorker(builder, certificatePath, certificatePassword);
            builder.Services.AddScoped<IProductionGrantAuthority>(_ => new ReadinessGrantAuthority { Ready = true });

            using var app = builder.Build();
            using var scope = app.Services.CreateScope();

            Assert.True(ProductionReadiness.IsMessagingEnabled(scope.ServiceProvider));
            Assert.True(ProductionReadiness.HasEnrollmentServices(scope.ServiceProvider));
            // The composite event replay store is intentionally not registered yet, so the enabled
            // path must still fail the full messaging service set.
            Assert.False(ProductionReadiness.HasMessagingServices(scope.ServiceProvider));
            Assert.Equal("messaging_services_unavailable",
                await ProductionReadiness.GetFailureReasonAsync(scope.ServiceProvider, CancellationToken.None));
        }
        finally { TryDeleteDirectory(tempDir); }
    }

    [Fact]
    public void ProductionHost_AllowsMessagingHostingToBeDisabledByConfiguration()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-messaging-off-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var builder = CreateValidSqliteBuilder(
                Path.Combine(tempDir, "app.db"), Path.Combine(tempDir, "keys"));
            builder.Configuration["OpenConnect:Messaging:Enabled"] = "false";

            using var app = builder.Build();
            using var scope = app.Services.CreateScope();

            Assert.False(scope.ServiceProvider.GetRequiredService<IOptions<MessagingHostingOptions>>().Value.Enabled);
        }
        finally { TryDeleteDirectory(tempDir); }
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

            var keyXml = File.ReadAllText(Assert.Single(Directory.GetFiles(keysPath, "*.xml")));
            Assert.Contains("encryptedSecret", keyXml);
            Assert.DoesNotContain("<masterKey", keyXml);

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
    public void DataProtection_RotationRequiresRetainedPreviousCertificate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-g2-rotation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var keys = Path.Combine(tempDir, "keys");
            var oldDirectory = Path.Combine(tempDir, "old");
            var newDirectory = Path.Combine(tempDir, "new");
            var previousDirectory = Path.Combine(tempDir, "previous");
            Directory.CreateDirectory(oldDirectory);
            Directory.CreateDirectory(newDirectory);
            Directory.CreateDirectory(previousDirectory);
            var (oldCertificate, oldPassword) = EnsureTestCertificate(oldDirectory);
            var (newCertificate, newPassword) = EnsureTestCertificate(newDirectory);
            Assert.Throws<InvalidOperationException>(() => CreateValidSqliteBuilder(
                Path.Combine(tempDir, "app.db"), keys, newCertificate, newPassword, previousDirectory));
            File.Copy(oldCertificate, Path.Combine(previousDirectory, "old.pfx"));
            File.Copy(oldPassword, Path.Combine(previousDirectory, "old.pfx.password"));

            string ciphertext;
            using (var app = CreateValidSqliteBuilder(Path.Combine(tempDir, "app.db"), keys, oldCertificate, oldPassword).Build())
                ciphertext = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("rotation-test").Protect("sensitive");

            using (var app = CreateValidSqliteBuilder(Path.Combine(tempDir, "app.db"), keys, newCertificate, newPassword).Build())
                Assert.Throws<CryptographicException>(() => app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("rotation-test").Unprotect(ciphertext));

            using (var app = CreateValidSqliteBuilder(Path.Combine(tempDir, "app.db"), keys, newCertificate, newPassword, previousDirectory).Build())
            {
                Assert.Equal("sensitive", app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("rotation-test").Unprotect(ciphertext));
                var key = app.Services.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
                var xml = XDocument.Load(Path.Combine(keys, $"key-{key.KeyId:D}.xml"));
                var embedded = Assert.Single(xml.Descendants(), element => element.Name.LocalName == "X509Certificate");
                using var actual = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(embedded.Value));
                using var expected = X509CertificateLoader.LoadPkcs12FromFile(newCertificate, File.ReadAllText(newPassword));
                Assert.Equal(expected.Thumbprint, actual.Thumbprint);
            }
        }
        finally { TryDeleteDirectory(tempDir); }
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

            // A token with a tampered signature is rejected by ProductionIdentityExchange.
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
    public void SignedIdentityGrant_RejectsMismatchedTenantRepresentation()
    {
        var exchange = new ProductionIdentityExchange(ValidSigningKey, new InMemoryIdentityRevocationStore());
        var cloudTenant = Guid.NewGuid();
        var token = exchange.IssueToken(cloudTenant, "app-1", new PrincipalId(Ulid.NewUlid()),
            "docs.assistant", DateTimeOffset.UtcNow.AddMinutes(5));
        var payload = token.Split('.')[0].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
        var json = System.Text.Json.Nodes.JsonNode.Parse(Convert.FromBase64String(payload))!.AsObject();

        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        static string Sign(System.Text.Json.Nodes.JsonObject value)
        {
            var body = Encode(System.Text.Encoding.UTF8.GetBytes(value.ToJsonString()));
            var signature = HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ValidSigningKey), System.Text.Encoding.ASCII.GetBytes(body));
            return body + "." + Encode(signature);
        }

        json["CloudTenantId"] = cloudTenant.ToString("N");
        Assert.True(exchange.TryValidate(Sign(json), out var equivalent));
        Assert.Equal(CloudTenantIdentity.ToHostTenantId(cloudTenant), equivalent!.HostTenantId);
        json["HostTenantId"] = CloudTenantIdentity.ToHostTenantId(Guid.NewGuid()).Value.ToString();
        Assert.False(exchange.TryValidate(Sign(json), out _));
        json["HostTenantId"] = CloudTenantIdentity.ToHostTenantId(cloudTenant).Value.ToString();
        json["Exp"] = long.MaxValue;
        Assert.False(exchange.TryValidate(Sign(json), out _));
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
        revocations.RevokeDevice(cloudTenantId, "maui-android", "device-active-1");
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

    private static WebApplicationBuilder CreateValidSqliteBuilder(
        string dbPath, string keysPath, string? certificatePath = null, string? passwordPath = null,
        string? previousDirectory = null, Action<DbContextOptionsBuilder>? configureDatabase = null)
    {
        if (certificatePath is null || passwordPath is null)
            (certificatePath, passwordPath) = EnsureTestCertificate(Path.GetDirectoryName(keysPath)!);
        var builder = CreateProductionBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"Data Source={dbPath}",
            ["OpenConnect:Assistant:DataProtectionKeysPath"] = keysPath,
            ["OpenConnect:Assistant:DataProtectionCertificatePath"] = certificatePath,
            ["OpenConnect:Assistant:DataProtectionCertificatePasswordFile"] = passwordPath,
            ["OpenConnect:Assistant:DataProtectionPreviousCertificatesPath"] = previousDirectory,
            ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
            ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
            ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
            ["OpenConnect:Assistant:Model:ApiKey"] = "sk-prod-valid-key-9876543210",
        });
        ProductionHostRegistration.ConfigureProductionServices(
            builder,
            configureDatabase ?? (options => options.UseSqlite($"Data Source={dbPath}")));
        return builder;
    }

    // Enrollment readiness constructs the cloud-bound authorizer and token issuer, so supply the
    // same authority and privacy certificate settings the real production host requires.
    private static void ConfigureCloudEnrollmentAuthority(
        WebApplicationBuilder builder, string directory, string certificatePath, string certificatePassword)
    {
        var authorityPath = Path.Combine(directory, "authority.pem");
        using (var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            certificatePath, certificatePassword, X509KeyStorageFlags.Exportable))
            File.WriteAllText(authorityPath, certificate.ExportCertificatePem());
        builder.Configuration["OpenConnect:Cloud:AuthorityOrigin"] = "https://cloud.example.test/";
        builder.Configuration["OpenConnect:Cloud:AuthorityServerCaPath"] = authorityPath;
        builder.Configuration["OpenConnect:CloudPrivacy:CertificatePath"] = certificatePath;
        builder.Configuration["OpenConnect:CloudPrivacy:CertificatePassword"] = certificatePassword;
    }

    // Mirrors Program.cs, which configures the messaging worker transport (and its mutual-TLS
    // client) before the production host so the full messaging service set can be resolved.
    private static void ConfigureMessagingWorker(
        WebApplicationBuilder builder, string certificatePath, string certificatePassword)
    {
        var directory = Path.GetDirectoryName(certificatePath)!;
        var authorityPath = Path.Combine(directory, "worker-authority.pem");
        var workerCertificatePath = Path.Combine(directory, "worker-client.crt");
        var workerKeyPath = Path.Combine(directory, "worker-client.key");
        using (var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            certificatePath, certificatePassword, X509KeyStorageFlags.Exportable))
        {
            var pem = certificate.ExportCertificatePem();
            File.WriteAllText(authorityPath, pem);
            File.WriteAllText(workerCertificatePath, pem);
            using var key = certificate.GetRSAPrivateKey()!;
            File.WriteAllText(workerKeyPath, key.ExportPkcs8PrivateKeyPem());
        }
        builder.Configuration["OPENCONNECT_WORKER_TOKEN"] = "messaging-worker-token";
        builder.Configuration["OPENCONNECT_WORKER_SIGNING_KEY"] = new string('a', 64);
        builder.Configuration["Workers:MutualTls:Enabled"] = "true";
        builder.Configuration["Workers:MutualTls:ClientCertificatePath"] = workerCertificatePath;
        builder.Configuration["Workers:MutualTls:ClientKeyPath"] = workerKeyPath;
        builder.Configuration["Workers:MutualTls:ServerCaPath"] = authorityPath;
        builder.Configuration["Workers:IMessaging:Endpoint"] = "https://worker.example.test/";
        builder.Services.AddSingleton(_ => new SecurityWorkerMtlsTransport(builder.Configuration, "Workers:MutualTls"));
    }

    // EnsureCreated builds the model schema without an EF migrations history. Record the model's
    // migrations so the production migration gate can be evaluated without a PostgreSQL server.
    private static async Task RecordModelMigrationsAsync(OpenConnectDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS \"__EFMigrationsHistory\" (" +
            "\"MigrationId\" TEXT NOT NULL CONSTRAINT \"PK___EFMigrationsHistory\" PRIMARY KEY, " +
            "\"ProductVersion\" TEXT NOT NULL)");
        foreach (var migration in db.Database.GetMigrations())
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({0}, {1})",
                migration, "10.0.0");
    }

    private static (string CertificatePath, string PasswordPath) EnsureTestCertificate(string directory)
    {
        var certificatePath = Path.Combine(directory, "protection.pfx");
        var passwordPath = Path.Combine(directory, "protection-password");
        if (!File.Exists(certificatePath))
        {
            const string password = "temporary-key-protection-password";
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=OpenConnect Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx, password));
            File.WriteAllText(passwordPath, password);
        }
        return (certificatePath, passwordPath);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* SQLite file handles on Windows may linger briefly during test teardown. */ }
    }
}
