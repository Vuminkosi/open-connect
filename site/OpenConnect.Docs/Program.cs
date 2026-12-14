using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Components.Blazor;
using OpenConnect.Core;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Services;
using OpenConnect.Privacy.Rules;
using OpenConnect.Privacy.Worker;

var builder = WebApplication.CreateBuilder(args);
GeneratedBootstrapConfiguration.Add(builder.Configuration, Environment.GetEnvironmentVariable("OPENCONNECT_GENERATED_CONFIG"));
OpenConnect.Bootstrap.PostgresSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_POSTGRES_PASSWORD_FILE"), "ConnectionStrings:CloudControlPlane");
OpenConnect.Bootstrap.WorkerSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_WORKER_TOKEN_FILE"),
    Environment.GetEnvironmentVariable("OPENCONNECT_SCAN_TOKEN_FILE"),
    Environment.GetEnvironmentVariable("OPENCONNECT_WORKER_SIGNING_KEY_FILE"));

var validateBetaAll = args.Contains("--validate-beta-all", StringComparer.OrdinalIgnoreCase);
var validateBetaCatalog = validateBetaAll || args.Contains("--validate-beta-catalog", StringComparer.OrdinalIgnoreCase);
if (validateBetaCatalog || args.Contains("--bootstrap-beta-catalog", StringComparer.OrdinalIgnoreCase))
{
    var manifestPath = builder.Configuration["OC_BETA_CATALOG_MANIFEST_PATH"];
    if (string.IsNullOrWhiteSpace(manifestPath) || !Path.IsPathFullyQualified(manifestPath))
        throw new InvalidOperationException("Beta catalog bootstrap configuration is incomplete.");
    var buffer = new byte[32769];
    await using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    var length = 0;
    while (length < buffer.Length)
    {
        var read = await stream.ReadAsync(buffer.AsMemory(length));
        if (read == 0)
            break;
        length += read;
    }
    var deployments = CloudBetaCatalogBootstrap.Parse(buffer.AsMemory(0, length), CloudBetaCatalogBootstrap.Expectations(builder.Configuration));
    var connection = CloudBetaCatalogBootstrap.ValidateCloudConnection(builder.Configuration, required: !validateBetaCatalog);
    if (validateBetaAll)
        CloudBetaCatalogBootstrap.ValidateBootstrapDatabaseTargets(builder.Configuration);
    if (validateBetaCatalog)
        return;
    var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>().UseNpgsql(connection).Options;
    await using var db = new CloudControlPlaneDbContext(options);
    if ((await db.Database.GetPendingMigrationsAsync()).Any())
        throw new InvalidOperationException("Cloud database migrations must be applied before catalog bootstrap.");
    await CloudBetaCatalogBootstrap.ApplyAsync(db, deployments, CancellationToken.None);
    return;
}

if (args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase))
{
    var migrateConnection = builder.Configuration.GetConnectionString("CloudControlPlane");
    if (string.IsNullOrWhiteSpace(migrateConnection))
        throw new InvalidOperationException("--migrate-only requires ConnectionStrings:CloudControlPlane.");
    var dbOptions = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
        .UseNpgsql(migrateConnection)
        .Options;
    await using var migrateDb = new CloudControlPlaneDbContext(dbOptions);
    await migrateDb.Database.MigrateAsync();
    return;
}

// Resolve local identity before authentication is configured so the cookie validator and the
// sign-in endpoint share exactly one validated issuer.
var localIdentity = builder.Services.AddCloudLocalIdentity(builder.Configuration);
if (localIdentity.Enabled && string.IsNullOrWhiteSpace(
        builder.Configuration[CloudLocalIdentityConfiguration.SectionPath + ":Issuer"]))
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [CloudLocalIdentityConfiguration.SectionPath + ":Issuer"] = localIdentity.Issuer,
    });

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    CloudForwardedHeaders.Configure(options, builder.Configuration["OpenConnect:Cloud:Forwarding:TrustedProxyAddress"],
        builder.Configuration["OpenConnect:Cloud:Forwarding:PublicHost"]);
});
var gatewayTrustSection = builder.Configuration.GetSection("OpenConnect:Cloud:GatewayTrust");
CloudGatewayClientTrust? gatewayTrust = null;
if (gatewayTrustSection.GetValue<bool>("Enabled"))
{
    gatewayTrust = new CloudGatewayClientTrust(gatewayTrustSection.GetSection("ClientCertificateSha256").Get<string[]>() ?? []);
}
var hostPrivacyTrustSection = builder.Configuration.GetSection("OpenConnect:Cloud:HostPrivacyTrust");
CloudGatewayClientTrust? hostPrivacyTrust = null;
if (hostPrivacyTrustSection.GetValue<bool>("Enabled"))
    hostPrivacyTrust = new CloudGatewayClientTrust(hostPrivacyTrustSection.GetSection("ClientCertificateSha256").Get<string[]>() ?? []);
CloudWorkerClientTrust? workerTrust = null;
var workerTrustSection = builder.Configuration.GetSection("OpenConnect:Cloud:WorkerTrust");
if (workerTrustSection.GetValue<bool>("Enabled"))
    workerTrust = new CloudWorkerClientTrust(workerTrustSection.GetSection("Certificates").Get<CloudWorkerCertificateBinding[]>() ?? [], gatewayTrust);
if (hostPrivacyTrust is not null && (gatewayTrust?.Overlaps(hostPrivacyTrust) == true || workerTrust?.Overlaps(hostPrivacyTrust) == true))
    throw new InvalidOperationException("Host privacy certificates must be separate from gateway and worker certificates.");
if (gatewayTrust is not null || workerTrust is not null || hostPrivacyTrust is not null)
    builder.WebHost.ConfigureKestrel(server => server.ConfigureHttpsDefaults(https =>
    {
        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
        https.ClientCertificateValidation = (certificate, _, _) => gatewayTrust?.IsTrusted(certificate, DateTimeOffset.UtcNow) == true ||
            hostPrivacyTrust?.IsTrusted(certificate, DateTimeOffset.UtcNow) == true ||
            workerTrust?.ResolveDeployment(certificate, DateTimeOffset.UtcNow) is not null;
    }));

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "__Host-OpenConnect.Cloud";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.Path = "/";
        options.LoginPath = "/cloud/sign-in";
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = async context =>
        {
            var identity = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                .GetSection("OpenConnect:Cloud:Identity");
            var issuer = context.Principal is null ? null : CloudIdentity.GetIssuer(context.Principal);
            if (CloudLocalIdentityIssuer.IsLocalIssuer(issuer))
            {
                var valid = localIdentity.Enabled &&
                    string.Equals(issuer, localIdentity.Issuer, StringComparison.Ordinal) &&
                    await context.HttpContext.RequestServices.GetRequiredService<CloudLocalSessionValidator>()
                        .ValidateAsync(context.Principal!, issuer, context.HttpContext.RequestAborted) ==
                        CloudLocalSessionValidation.Valid;
                if (!valid)
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
                return;
            }
            if (context.Principal is null || !CloudIdentity.IsEnabled(context.Principal, identity))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/cloud/api/v1"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            if (context.Request.Path.StartsWithSegments("/cloud/api/v1"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization(options => options.AddPolicy("CloudApi", policy =>
{
    policy.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme);
    policy.RequireAuthenticatedUser();
}));
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (context, _) =>
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return ValueTask.CompletedTask;
    };
    options.AddPolicy(CloudLocalSignInEndpoints.RateLimitPolicy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            CloudLocalSignInEndpoints.ClientPartitionKey(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<CloudOperatorAccess>();
builder.Services.AddHttpClient<CloudProviderFailoverTelemetryService>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
builder.Services.AddSingleton<ICloudSecurityEvidenceStore, CloudSecurityEvidenceStore>();
builder.Services.AddSingleton<ISecurityEvidenceSink>(sp => sp.GetRequiredService<ICloudSecurityEvidenceStore>());
builder.Services.AddSingleton<SecurityPlaygroundDemoCounters>();
var securityWorkerSection = builder.Configuration.GetSection("OpenConnect:SecurityWorker");
var securityWorkerEndpointRaw = securityWorkerSection["Endpoint"];
if (Uri.TryCreate(securityWorkerEndpointRaw, UriKind.Absolute, out var securityWorkerEndpoint))
{
    var workerClientOptions = new SecurityWorkerClientOptions
    {
        Endpoint = securityWorkerEndpoint,
        BearerToken = securityWorkerSection["BearerToken"],
        RequireAuthenticatedTransport = securityWorkerSection.GetValue("RequireAuthenticatedTransport", true),
        AllowInsecureLoopbackHttpInDevelopment = securityWorkerSection.GetValue("AllowInsecureLoopbackHttpInDevelopment", false),
    };
    if (securityWorkerSection.GetValue<bool>("MutualTlsEnabled"))
    {
        builder.Services.AddSingleton<SecurityWorkerMtlsTransport>();
        builder.Services.AddSingleton<ISecurityWorkerClient>(sp =>
            new HttpSecurityWorkerClient(workerClientOptions, sp.GetRequiredService<SecurityWorkerMtlsTransport>().Handler,
                sp.GetRequiredService<TimeProvider>()));
    }
    else
    {
        builder.Services.AddSingleton<ISecurityWorkerClient>(sp =>
            new HttpSecurityWorkerClient(workerClientOptions, timeProvider: sp.GetRequiredService<TimeProvider>()));
    }
}
builder.Services.AddScoped<CloudSecurityEvidenceQueryService>();
builder.Services.AddSingleton<SecurityPlaygroundRuntimeService>();

var cloudOidc = builder.Configuration.GetSection("OpenConnect:Cloud:Identity");
var cloudIdentityEnabled = cloudOidc.GetValue<bool>("Enabled");
var googleIdentityEnabled = cloudOidc.GetValue<bool>("Google:Enabled");
var cloudDatabaseConnection = builder.Configuration.GetConnectionString("CloudControlPlane");
var hostAccessEnabled = builder.Configuration.GetValue<bool>("OpenConnect:Assistant:HostAccess:Enabled");
if (!string.IsNullOrWhiteSpace(cloudDatabaseConnection))
{
    builder.Services.AddDbContextFactory<CloudControlPlaneDbContext>(options => options.UseNpgsql(cloudDatabaseConnection));
    var applicationGrantKeyPath = builder.Configuration["OpenConnect:Cloud:ApplicationGrantKeyFile"];
    if (!string.IsNullOrWhiteSpace(applicationGrantKeyPath))
        builder.Services.AddSingleton(services => CloudApplicationGrantIssuer.FromFile(
            services.GetRequiredService<IDbContextFactory<CloudControlPlaneDbContext>>(),
            services.GetRequiredService<TimeProvider>(), applicationGrantKeyPath));
    if (hostAccessEnabled)
    {
        HostAccessIdentities.AssertReserved();
        builder.Services.TryAddScoped<ICloudBootstrapAuditStore, EfCloudBootstrapAuditStore>();
        builder.Services.AddScoped<IHostAccessIdentityStore, EfHostAccessIdentityStore>();
        builder.Services.AddScoped<CloudHostAccessProvisioning>();
    }
    builder.Services.AddPersistentCloudSecurityEvidence<CloudControlPlaneDbContext>();
    builder.Services.AddScoped<ICloudTenantStore, EfCloudTenantStore>();
    builder.Services.AddScoped<ICloudInvitationStore, EfCloudInvitationStore>();
    builder.Services.AddScoped<CloudInvitationService>();
    builder.Services.AddScoped<CloudControlPlaneService>();
    builder.Services.AddScoped<ICloudCapabilityReader, EfCloudCapabilityReader>();
    builder.Services.AddScoped<ICloudCapabilitySelectionStore, EfCloudCapabilitySelectionStore>();
    builder.Services.AddScoped<CloudCapabilityService>();
    builder.Services.AddScoped<ICloudCredentialStore, EfCloudCredentialStore>();
    builder.Services.AddScoped<CloudCredentialService>();
    builder.Services.AddScoped<ICloudMachineCapabilityReader, EfCloudMachineCapabilityReader>();
    builder.Services.AddScoped<CloudMachineAuthorizationService>();
    builder.Services.AddSingleton(new CloudClassificationPrivacyService(new RulesSecurityDetector()));
    builder.Services.AddSingleton(new CloudInferencePrivacyService(new RulesSecurityDetector()));
    builder.Services.AddCloudVoiceFeature();
    builder.Services.AddCloudTranslationFeature();
    builder.Services.AddScoped<ICloudInferencePrivacyEvidenceStore, EfCloudInferencePrivacyEvidenceStore>();
    builder.Services.AddScoped<ICloudAnalyticsPrivacyEvidenceStore, EfCloudAnalyticsPrivacyEvidenceStore>();
    builder.Services.AddScoped<ICloudKnowledgeEmbeddingPrivacyEvidenceStore, EfCloudKnowledgeEmbeddingPrivacyEvidenceStore>();
    builder.Services.AddScoped<ICloudAnalyticsPrivacyReader, EfCloudAnalyticsPrivacyReader>();
    builder.Services.AddScoped<ICloudKnowledgeEmbeddingPrivacyReader, EfCloudKnowledgeEmbeddingPrivacyReader>();
    builder.Services.AddScoped<ICloudAnalyticsComputeUsageReader, EfCloudAnalyticsComputeUsageReader>();
    builder.Services.AddScoped<ICloudKnowledgeEmbeddingUsageReader, EfCloudKnowledgeEmbeddingUsageReader>();
    builder.Services.AddSingleton(new CloudAnalyticsPrivacyService(new RulesSecurityDetector()));
    builder.Services.AddSingleton(new CloudJsonPrivacyService(new RulesSecurityDetector()));
    builder.Services.AddSingleton(new CloudInferenceOutputPrivacyService(new RulesSecurityDetector()));
    builder.Services.AddScoped<ICloudInferenceOutputEvidenceStore, EfCloudInferenceOutputEvidenceStore>();
    builder.Services.AddScoped<ICloudInferenceAccessStore, EfCloudInferenceAccessStore>();
    builder.Services.AddSingleton(new CloudLiveUIPrivacyService(new RulesSecurityDetector()));
    builder.Services.AddScoped<ICloudLiveUIPrivacyEvidenceStore, EfCloudLiveUIPrivacyEvidenceStore>();
    builder.Services.AddScoped<ICloudLiveUIClaimStore, EfCloudLiveUIClaimStore>();
    builder.Services.AddScoped<CloudLiveUIClaimService>();
    builder.Services.AddScoped<ICloudLiveUIConsumptionStore, EfCloudLiveUIConsumptionStore>();
    builder.Services.AddScoped<CloudLiveUIConsumptionService>();
    builder.Services.AddScoped<ICloudLiveUISettlementStore, EfCloudLiveUISettlementStore>();
    builder.Services.AddScoped<CloudLiveUISettlement>();
    builder.Services.AddScoped<ICloudLiveUIDualQuotaStore, EfCloudLiveUIDualQuotaStore>();
    builder.Services.AddScoped<CloudLiveUIDualQuotaService>();
    builder.Services.AddScoped<ICloudLiveUIMeteredConsumptionStore, EfCloudLiveUIConsumptionStore>();
    builder.Services.AddScoped<CloudLiveUIMeteredConsumption>();
    builder.Services.AddScoped<ICloudLiveUIDualSettlementStore, EfCloudLiveUIDualSettlementStore>();
    builder.Services.AddScoped<CloudLiveUIDualSettlement>();
    builder.Services.AddSingleton(new CloudLiveUIOutputPrivacyService(new RulesSecurityDetector()));
    builder.Services.AddScoped<ICloudLiveUIOutputEvidenceStore, EfCloudLiveUIOutputEvidenceStore>();
    builder.Services.AddScoped<ICloudLiveUIAccessStore, EfCloudLiveUIAccessStore>();
    builder.Services.AddScoped<ICloudPrivacyEvidenceStore, EfCloudPrivacyEvidenceStore>();
    builder.Services.AddScoped<ICloudHostPrivacyEvidenceStore, CloudHostPrivacyEvidenceStore>();
    builder.Services.AddScoped<CloudApplicationGrantAuthority>();
    builder.Services.AddScoped<CloudDelegatedCredentialAuthority>();
    builder.Services.AddScoped<CloudDelegatedCredentialIssuer>();
    builder.Services.AddScoped<ICloudPrivacyObservationReader, EfCloudPrivacyObservationReader>();
    builder.Services.AddScoped<ICloudPrivacyCaseReader, EfCloudPrivacyCaseReader>();
    builder.Services.AddScoped<ICloudHostPrivacyObservationReader, CloudHostPrivacyObservationReader>();
    builder.Services.AddScoped<ICloudHostPrivacyCaseReader, CloudHostPrivacyObservationReader>();
    builder.Services.AddScoped<ICloudPrivacyStatisticsReader, EfCloudPrivacyStatisticsReader>();
    builder.Services.AddScoped<CloudPrivacyObservationService>();
    builder.Services.AddScoped<ICloudQuotaStore, EfCloudQuotaStore>();
    builder.Services.AddScoped<ICloudQuotaReader, EfCloudQuotaReader>();
    builder.Services.AddScoped<CloudQuotaQueryService>();
    builder.Services.AddScoped<ICloudUsageReader, EfCloudUsageReader>();
    builder.Services.AddScoped<CloudUsageQueryService>();
    builder.Services.AddScoped<ICloudUsageSummaryReader, EfCloudUsageSummaryReader>();
    builder.Services.AddScoped<CloudUsageSummaryService>();
    builder.Services.AddScoped<CloudQuotaService>();
    builder.Services.AddScoped<ICloudQuotaRecoveryStore, EfCloudQuotaRecoveryStore>();
    builder.Services.AddScoped<CloudQuotaRecovery>();
    builder.Services.AddScoped<ICloudLiveUIUnclaimedRecoveryStore, EfCloudLiveUIUnclaimedRecoveryStore>();
    builder.Services.AddScoped<ICloudLiveUIUnconsumedRecoveryStore, EfCloudLiveUIUnconsumedRecoveryStore>();
    builder.Services.AddScoped<CloudLiveUIObservedRecovery>();
    builder.Services.AddScoped<CloudInferenceObservedRecovery>();
    builder.Services.AddScoped<ICloudLiveUIReconciliationReader, EfCloudLiveUIReconciliationReader>();
    builder.Services.AddScoped<CloudLiveUIReconciliation>();
    builder.Services.AddScoped<ICloudInferenceReconciliationReader, EfCloudInferenceReconciliationReader>();
    builder.Services.AddScoped<CloudInferenceReconciliation>();
    builder.Services.AddScoped<ICloudUnconsumedClaimRecoveryStore, EfCloudUnconsumedClaimRecoveryStore>();
    builder.Services.AddScoped<CloudUnconsumedClaimRecovery>();
    if (builder.Configuration.GetValue<bool>("OpenConnect:Cloud:QuotaRecovery:UnconsumedClaimsEnabled"))
    {
        builder.Services.AddHostedService<CloudUnconsumedClaimRecoveryWorker>();
        builder.Services.AddHostedService<CloudLiveUIUnconsumedRecoveryWorker>();
    }
    if (builder.Configuration.GetValue<bool>("OpenConnect:Cloud:QuotaRecovery:Enabled"))
    {
        builder.Services.AddHostedService<CloudQuotaRecoveryWorker>();
        builder.Services.AddHostedService<CloudLiveUIUnclaimedRecoveryWorker>();
        builder.Services.AddHostedService<CloudLiveUIObservedRecoveryWorker>();
        builder.Services.AddHostedService<CloudInferenceObservedRecoveryWorker>();
    }
    builder.Services.AddScoped<ICloudRegionPolicyStore, EfCloudRegionPolicyStore>();
    builder.Services.AddScoped<CloudRegionPolicyService>();
    builder.Services.AddScoped<ICloudInferenceModelPolicyStore, EfCloudInferenceModelPolicyStore>();
    builder.Services.AddScoped<CloudInferenceModelPolicyService>();
    builder.Services.AddScoped<CloudExternalInferenceApprovals>();
    builder.Services.AddScoped<CloudExternalInferencePrivacyEvidence>();
    builder.Services.AddScoped<ICloudCatalogRegionsStore, EfCloudCatalogRegionsStore>();
    builder.Services.AddScoped<CloudCatalogRegionsService>();
    builder.Services.AddScoped<CloudOperatorCatalogRegionsService>();
    builder.Services.AddScoped<ICloudCapabilityAvailabilityStore, EfCloudCapabilityAvailabilityStore>();
    builder.Services.AddScoped<CloudCapabilityAvailabilityService>();
    builder.Services.AddScoped<CloudOperatorCapabilityAvailabilityService>();
    builder.Services.AddScoped<ICloudExecutionClaimStore, EfCloudExecutionClaimStore>();
    builder.Services.AddScoped<CloudExecutionClaimService>();
    builder.Services.AddScoped<EfCloudExecutionConsumptionStore>();
    builder.Services.AddScoped<ICloudExecutionConsumptionStore>(services => services.GetRequiredService<EfCloudExecutionConsumptionStore>());
    builder.Services.AddScoped<ICloudAnalyticsConsumptionStore, EfCloudAnalyticsConsumptionStore>();
    builder.Services.AddScoped<ICloudKnowledgeEmbeddingConsumptionStore, EfCloudKnowledgeEmbeddingConsumptionStore>();
    builder.Services.AddScoped<ICloudAnalyticsCompletionStore, EfCloudAnalyticsCompletionStore>();
    builder.Services.AddScoped<ICloudKnowledgeEmbeddingCompletionStore, EfCloudKnowledgeEmbeddingCompletionStore>();
    builder.Services.AddScoped<CloudExecutionConsumptionService>();
    builder.Services.AddScoped<ICloudInferenceConsumptionStore, EfCloudInferenceConsumptionStore>();
    builder.Services.AddScoped<CloudInferenceConsumptionService>();
    builder.Services.AddScoped<ICloudInferenceTokenSettlementStore, EfCloudInferenceTokenSettlementStore>();
    builder.Services.AddScoped<CloudInferenceTokenSettlement>();
    builder.Services.AddScoped<CloudInferenceTokenObservation>();
    builder.Services.AddScoped<ICloudWorkerReadinessStore, EfCloudWorkerReadinessStore>();
    builder.Services.AddScoped<CloudWorkerReadiness>();
    builder.Services.AddScoped<ICloudExecutionCompletionStore, EfCloudExecutionCompletionStore>();
    builder.Services.AddScoped<CloudExecutionCompletionService>();
    builder.Services.AddScoped<ICloudQuotaAdministrationStore, EfCloudQuotaAdministrationStore>();
    builder.Services.AddScoped<CloudQuotaAdministration>();
    builder.Services.AddScoped<ICloudEntitlementAdministrationStore, EfCloudEntitlementAdministrationStore>();
    builder.Services.AddScoped<CloudEntitlementAdministration>();
    builder.Services.AddScoped<CloudOperatorEntitlementAdministration>();
    builder.Services.AddScoped<ICloudDeploymentStore, EfCloudDeploymentStore>();
    builder.Services.AddScoped<CloudDeploymentRegistry>();
    builder.Services.AddScoped<EfCloudClassificationDeploymentReader>();
    builder.Services.AddScoped<ICloudClassificationDeploymentReader>(services => services.GetRequiredService<EfCloudClassificationDeploymentReader>());
    builder.Services.AddScoped<ICloudAnalyticsDeploymentReader, EfCloudAnalyticsDeploymentReader>();
    builder.Services.AddScoped<ICloudKnowledgeEmbeddingDeploymentReader, EfCloudKnowledgeEmbeddingDeploymentReader>();
    builder.Services.AddScoped<CloudClassificationDeploymentService>();
    builder.Services.AddScoped<CloudOperatorDeploymentService>();
    builder.Services.AddHttpClient<CloudIdentityDiscoveryProbe>()
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
    builder.Services.AddScoped<CloudReadinessService>();
}
builder.Services.AddCloudIdentityProviders(cloudOidc);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSingleton<DocumentationContentStore>();
builder.Services.AddSingleton<DocumentationSearchService>();
builder.Services.AddSingleton<GeneratedApiStore>();
builder.Services.AddSingleton<OpenConnect.Docs.Services.Voice.LiveVoiceBenchmarkService>();
builder.Services.AddOpenConnect(options => options.Privacy.Enabled = true);
builder.Services.AddOpenConnectComponents();

builder.Services.AddDocumentationAssistant(builder.Configuration, builder.Environment);

var app = builder.Build();
var content = app.Services.GetRequiredService<DocumentationContentStore>();
content.Load();

// Provision or reconcile the single local bootstrap administrator before serving requests.
if (localIdentity.Enabled && localIdentity.BootstrapEnabled)
    await CloudLocalBootstrapHost.RunAsync(app.Services, localIdentity, app.Logger, CancellationToken.None);

// Provision the reserved first-party host identity and entitlement seed when enabled.
if (hostAccessEnabled && !string.IsNullOrWhiteSpace(cloudDatabaseConnection))
{
    await using var hostAccessScope = app.Services.CreateAsyncScope();
    await hostAccessScope.ServiceProvider.GetRequiredService<CloudHostAccessProvisioning>()
        .ReconcileAsync(CancellationToken.None);
}

app.UseExceptionHandler("/error");
if (!app.Environment.IsDevelopment())
{
    app.UseForwardedHeaders();
    app.UseHsts();
}

var staticFileContentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
staticFileContentTypes.Mappings[".onnx"] = "application/octet-stream";
staticFileContentTypes.Mappings[".wasm"] = "application/wasm";
staticFileContentTypes.Mappings[".mjs"] = "text/javascript";
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = staticFileContentTypes });
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/cloud/api/v1"))
    {
        context.Response.Headers.CacheControl = "no-store";
    }
    try
    {
        await next();
    }
    catch (Exception exception) when (
        context.Request.Path.StartsWithSegments("/cloud/api/v1") &&
        CloudDatabaseFailure.IsDatabaseFailure(exception))
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("OpenConnect.Cloud.Api")
            .LogWarning("Cloud control-plane request failed because its database is unavailable.");
        context.Response.Clear();
        await Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Cloud control plane is temporarily unavailable.").ExecuteAsync(context);
    }
});
if (gatewayTrust is not null)
{
    app.MapCloudGatewayReadiness(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudGatewayAuthorization(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudClassificationPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferencePrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudVoiceGatewayEndpoints(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudTranslationPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudTranslationQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudTranslationDeployment(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudTranslationClaim(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceOutputPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceAccess(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIDualQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIClaim(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIOutputPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIAccess(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudClassificationDeployment(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudAnalyticsDeployment(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudKnowledgeEmbeddingDeployment(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudFingerprintKeyLookup(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudClassificationQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudAnalyticsQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudKnowledgeEmbeddingQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudAnalyticsPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudKnowledgeEmbeddingPrivacy(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudAnalyticsClaim(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudKnowledgeEmbeddingClaim(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudKnowledgeEmbeddingCompletion(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudAnalyticsCompletion(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceFingerprintKeyLookup(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceQuota(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceClaim(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudClassificationClaim(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudClassificationCompletion(gatewayTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
}
if (hostPrivacyTrust is not null)
{
    app.MapCloudHostPrivacyEvidence(hostPrivacyTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudApplicationGrantAuthority(hostPrivacyTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudSecurityEvidenceIngestion(hostPrivacyTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
}
app.MapSecurityPlaygroundDemoEndpoints();
if (workerTrust is not null)
{
    app.MapCloudClassificationConsumption(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudAnalyticsConsumption(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudKnowledgeEmbeddingConsumption(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceConsumption(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudVoiceWorkerEndpoints(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIConsumption(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUISettlement(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIMeteredConsumption(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudLiveUIDualSettlement(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudInferenceTokenSettlement(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
    app.MapCloudWorkerReadiness(workerTrust, !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
}
app.MapCloudControlPlaneEndpoints(cloudOidc["Authority"], !string.IsNullOrWhiteSpace(cloudDatabaseConnection));
app.MapCloudProviderFailoverTelemetry();
app.MapCloudLiveUIReconciliation(!string.IsNullOrWhiteSpace(cloudDatabaseConnection));
app.MapCloudInferenceReconciliation(!string.IsNullOrWhiteSpace(cloudDatabaseConnection));
app.MapCloudIdentityEndpoints(cloudIdentityEnabled, googleIdentityEnabled, localIdentity);
app.MapCloudLocalSignInEndpoints(localIdentity, cloudIdentityEnabled, googleIdentityEnabled);

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", (DocumentationContentStore store) =>
    store.IsLoaded
        ? Results.Ok(new { status = "ready", documents = store.Documents.Count })
        : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Documentation content is not ready."));
app.MapGet("/health/release-ready", async (HttpContext context, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var traceId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Trace-Id"] = traceId;
    var dbConfigured = !string.IsNullOrWhiteSpace(cloudDatabaseConnection);
    var readiness = context.RequestServices.GetService<CloudReadinessService>();
    if (readiness is null)
    {
        return Results.Json(
            new { status = "degraded", ready = false, traceId, reason = "cloud_database_unconfigured" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    var report = await readiness.GetReleaseReadinessAsync(configuration, dbConfigured, cancellationToken);
    return Results.Json(
        new { report.Status, report.Ready, traceId, report.CheckedAtUtc, report.Components },
        statusCode: report.Ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
});
app.MapGet("/sitemap.xml", (HttpContext context, DocumentationContentStore store) =>
{
    var origin = $"{context.Request.Scheme}://{context.Request.Host}";
    var urls = new[] { $"{origin}/", $"{origin}/docs" }
        .Concat(store.Documents.Select(d => $"{origin}/docs/{d.Version}/{d.Slug}"));
    var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">" +
        string.Concat(urls.Select(url => $"<url><loc>{System.Security.SecurityElement.Escape(url)}</loc></url>")) +
        "</urlset>";
    return Results.Text(xml, "application/xml");
});

app.MapRazorComponents<OpenConnect.Docs.Components.App>()
    .AddInteractiveServerRenderMode();

app.Run();
