using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

[Collection("Cloud PostgreSQL")]
public sealed class CloudControlPlaneEndpointTests
{
    private const string TestIssuer = "https://issuer.example";

    [Fact]
    public async Task AssistantGrantIssuanceRequiresAuthenticationAntiforgeryAndIssuer()
    {
        var store = new StubTenantStore((_, _, _, _) => (null, false));
        await using var app = CreateApp(store, databaseConfigured: true);
        await app.StartAsync();
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var client = CreateClient(app, handler);
        var path = $"/cloud/api/v1/tenants/{Guid.NewGuid():D}/applications/{Guid.NewGuid():D}/assistant-grants";
        using var anonymous = new HttpRequestMessage(HttpMethod.Post, path);
        anonymous.Headers.Add("X-Test-Anonymous", "true");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anonymous)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path, null)).StatusCode);
        var token = await GetAntiforgeryTokenAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", token);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [CloudPostgresFact]
    public async Task ExternalProviderApprovalRequiresMembershipAntiforgeryAndRevision()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_TEST_DATABASE")!;
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>().UseNpgsql(connection).Options;
        var factory = new Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<CloudControlPlaneDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        var store = new EfCloudTenantStore(factory, TimeProvider.System);
        var owner = new CloudSubject(TestIssuer, "user-1");
        var tenant = await store.CreateTenantAsync(owner, "HTTP external approval", default);
        var appRecord = (await store.CreateApplicationAsync(owner, tenant.Id, "Production app", "Production", default)).Application!;
        var other = await store.CreateTenantAsync(new CloudSubject(TestIssuer, "other-user"), "Other tenant", default);
        var otherApp = (await store.CreateApplicationAsync(new CloudSubject(TestIssuer, "other-user"), other.Id, "Other app", "Production", default)).Application!;
        await using var app = CreateApp(store, databaseConfigured: true, connection);
        await app.StartAsync();
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var client = CreateClient(app, handler);
        var path = $"/cloud/api/v1/tenants/{tenant.Id:D}/applications/{appRecord.Id:D}/external-inference/meta-model-api?modelId=muse-spark-1.3";
        using var anonymous = new HttpRequestMessage(HttpMethod.Get, path);
        anonymous.Headers.Add("X-Test-Anonymous", "true");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anonymous)).StatusCode);
        var otherPath = $"/cloud/api/v1/tenants/{other.Id:D}/applications/{otherApp.Id:D}/external-inference/meta-model-api?modelId=muse-spark-1.3";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(otherPath)).StatusCode);
        var initial = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.Equal("\"0\"", initial.Headers.ETag?.ToString());
        Assert.Equal(new CloudExternalInferenceApprovalView(false, 0), await initial.Content.ReadFromJsonAsync<CloudExternalInferenceApprovalView>());
        using var noCsrf = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(new { allowed = true }) };
        noCsrf.Headers.Add("If-Match", "\"0\"");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(noCsrf)).StatusCode);
        var csrf = await GetAntiforgeryTokenAsync(client);
        async Task<HttpResponseMessage> Put(string revision, string json)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Add("If-Match", revision);
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            return await client.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Put("\"0\"", "{\"allowed\":true,\"Allowed\":false}")).StatusCode);
        var approved = await Put("\"0\"", "{\"allowed\":true}");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal("\"1\"", approved.Headers.ETag?.ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await Put("\"0\"", "{\"allowed\":false}")).StatusCode);
        var revoked = await Put("\"1\"", "{\"allowed\":false}");
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(new CloudExternalInferenceApprovalView(false, 2), await revoked.Content.ReadFromJsonAsync<CloudExternalInferenceApprovalView>());
    }

    [CloudPostgresFact]
    public async Task CreateTenant_PersistsAuthenticatedOwnerAndRequiresAntiforgery()
    {
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_TEST_DATABASE")).Options;
        var factory = new Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<CloudControlPlaneDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        var store = new EfCloudTenantStore(factory, TimeProvider.System);
        await using var app = CreateApp(store, databaseConfigured: true,
            Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_TEST_DATABASE"), realCapabilities: true);
        await app.StartAsync();
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var client = CreateClient(app, handler);

        using var anonymous = new HttpRequestMessage(HttpMethod.Post, "/cloud/api/v1/tenants")
        {
            Content = JsonContent.Create(new CreateCloudTenantRequest("Tenant")),
        };
        anonymous.Headers.Add("X-Test-Anonymous", "true");
        using var anonymousResponse = await client.SendAsync(anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        var denied = await client.PostAsJsonAsync("/cloud/api/v1/tenants", new CreateCloudTenantRequest("Tenant"));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        await using (var before = await factory.CreateDbContextAsync())
            Assert.False(await before.Tenants.AnyAsync(x => x.Name == "Tenant"));
        var token = await GetAntiforgeryTokenAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/cloud/api/v1/tenants")
        {
            Content = JsonContent.Create(new CreateCloudTenantRequest("Tenant")),
        };
        request.Headers.Add("X-CSRF-TOKEN", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tenant = await response.Content.ReadFromJsonAsync<CloudTenantSummary>();
        Assert.NotNull(tenant);
        Assert.Equal("Owner", tenant.Role);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.True(await verify.Memberships.AnyAsync(x => x.TenantId == tenant.Id && x.SubjectIssuer == TestIssuer &&
            x.SubjectId == "user-1" && x.Role == "Owner"));
        Assert.Equal(1, await verify.Tenants.CountAsync(x => x.Id == tenant.Id));

        using var applicationRequest = new HttpRequestMessage(HttpMethod.Post, $"/cloud/api/v1/tenants/{tenant.Id:D}/applications")
        {
            Content = JsonContent.Create(new CreateCloudApplicationRequest("Production app", "Production")),
        };
        applicationRequest.Headers.Add("X-CSRF-TOKEN", token);
        using var applicationResponse = await client.SendAsync(applicationRequest);
        Assert.Equal(HttpStatusCode.Created, applicationResponse.StatusCode);
        var application = await applicationResponse.Content.ReadFromJsonAsync<CloudApplicationSummary>();
        Assert.NotNull(application);
        Assert.Equal(tenant.Id, application.TenantId);
        Assert.Equal("Production", application.Environment);
        Assert.True(await verify.Applications.AnyAsync(x => x.Id == application.Id && x.TenantId == tenant.Id &&
            x.Environment == "Production"));
        Assert.False(await verify.TenantEntitlements.AnyAsync(x => x.TenantId == tenant.Id));
        Assert.False(await verify.ApplicationCapabilitySelections.AnyAsync(x => x.ApplicationId == application.Id));

        // Exercise the policies required for the documented Meta onboarding flow.
        async Task SetPolicy(string path, object body)
        {
            using var initialPolicy = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, initialPolicy.StatusCode);
            Assert.Equal("\"0\"", initialPolicy.Headers.ETag?.ToString());
            using var update = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body) };
            update.Headers.Add("X-CSRF-TOKEN", token);
            update.Headers.Add("If-Match", initialPolicy.Headers.ETag!.ToString());
            using var updated = await client.SendAsync(update);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal("\"1\"", updated.Headers.ETag?.ToString());
        }
        await SetPolicy($"/cloud/api/v1/tenants/{tenant.Id:D}/region-policy", new { allowedRegions = new[] { "region-a" } });
        await SetPolicy($"/cloud/api/v1/tenants/{tenant.Id:D}/inference-model-policy", new { allowedModels = new[] { "muse-spark-1.3" } });
        var actor = new CloudSubject(TestIssuer, "user-1");
        var modelPolicy = new CloudInferenceModelPolicyService(new EfCloudInferenceModelPolicyStore(factory, TimeProvider.System));
        var regionPolicy = new CloudRegionPolicyService(new EfCloudRegionPolicyStore(factory, TimeProvider.System));
        Assert.True(await modelPolicy.IsAllowedAsync(tenant.Id, "muse-spark-1.3", default));
        Assert.Contains("region-a", (await regionPolicy.GetAsync(actor, tenant.Id, default)).Policy!.AllowedRegions);

        // Simulate the platform operator granting this isolated test tenant an available capability.
        await using (var setup = await factory.CreateDbContextAsync())
        {
            await setup.Capabilities.Where(x => x.Id == "inference.chat")
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.PlatformAvailability, "available"));
            setup.TenantEntitlements.Add(new CloudTenantEntitlement { TenantId = tenant.Id, CapabilityId = "inference.chat", PlanGranted = true, Revision = 1 });
            await setup.SaveChangesAsync();
        }
        async Task<HttpResponseMessage> SelectCapability(string path)
        {
            using var selection = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(new { enabled = true }) };
            selection.Headers.Add("X-CSRF-TOKEN", token);
            selection.Headers.Add("If-Match", "\"0\"");
            return await client.SendAsync(selection);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await SelectCapability($"/cloud/api/v1/tenants/{tenant.Id:D}/capabilities/inference.chat")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SelectCapability($"/cloud/api/v1/tenants/{tenant.Id:D}/applications/{application.Id:D}/capabilities/inference.chat")).StatusCode);
        using var createCredential = new HttpRequestMessage(HttpMethod.Post, $"/cloud/api/v1/tenants/{tenant.Id:D}/applications/{application.Id:D}/credentials")
        {
            Content = JsonContent.Create(new { scopes = new[] { "inference.chat" }, expiresAt = DateTimeOffset.UtcNow.AddHours(1) }),
        };
        createCredential.Headers.Add("X-CSRF-TOKEN", token);
        using var issued = await client.SendAsync(createCredential);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        using var issuedBody = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        Assert.True(issuedBody.RootElement.GetProperty("shownOnce").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(issuedBody.RootElement.GetProperty("secret").GetString()));

        var approvalPath = $"/cloud/api/v1/tenants/{tenant.Id:D}/applications/{application.Id:D}/external-inference/meta-model-api?modelId=muse-spark-1.3";
        using var initial = await client.GetAsync(approvalPath);
        Assert.Equal(new CloudExternalInferenceApprovalView(false, 0), await initial.Content.ReadFromJsonAsync<CloudExternalInferenceApprovalView>());
        using var approve = new HttpRequestMessage(HttpMethod.Put, approvalPath) { Content = JsonContent.Create(new { allowed = true }) };
        approve.Headers.Add("X-CSRF-TOKEN", token);
        approve.Headers.Add("If-Match", "\"0\"");
        using var approved = await client.SendAsync(approve);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal(new CloudExternalInferenceApprovalView(true, 1), await approved.Content.ReadFromJsonAsync<CloudExternalInferenceApprovalView>());

        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, $"/cloud/api/v1/tenants/{tenant.Id:D}/applications")
        {
            Content = JsonContent.Create(new CreateCloudApplicationRequest("Second app", "Production")),
        };
        secondRequest.Headers.Add("X-CSRF-TOKEN", token);
        using var secondResponse = await client.SendAsync(secondRequest);
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);
        var second = await secondResponse.Content.ReadFromJsonAsync<CloudApplicationSummary>();
        Assert.NotNull(second);
        var secondPath = $"/cloud/api/v1/tenants/{tenant.Id:D}/applications/{second.Id:D}/external-inference/meta-model-api?modelId=muse-spark-1.3";
        using var secondApproval = await client.GetAsync(secondPath);
        Assert.Equal(new CloudExternalInferenceApprovalView(false, 0), await secondApproval.Content.ReadFromJsonAsync<CloudExternalInferenceApprovalView>());

        using var secondCredential = new HttpRequestMessage(HttpMethod.Post, $"/cloud/api/v1/tenants/{tenant.Id:D}/applications/{second.Id:D}/credentials")
        {
            Content = JsonContent.Create(new { scopes = new[] { "inference.chat" }, expiresAt = DateTimeOffset.UtcNow.AddHours(1) }),
        };
        secondCredential.Headers.Add("X-CSRF-TOKEN", token);
        using var secondCredentialResponse = await client.SendAsync(secondCredential);
        Assert.Equal(HttpStatusCode.Conflict, secondCredentialResponse.StatusCode);
        Assert.False(await verify.Credentials.AnyAsync(x => x.ApplicationId == second.Id));
    }

    [Fact]
    public async Task CreateApplication_Returns403ForbiddenForMemberAnd404NotFoundForNonMemberWithTraceId()
    {
        var forbiddenTenantId = Guid.NewGuid();
        var outsiderTenantId = Guid.NewGuid();
        var store = new StubTenantStore((subject, tenantId, name, env) =>
            tenantId == forbiddenTenantId
                ? (null, true)
                : (null, false));

        await using var app = CreateApp(store, databaseConfigured: true);
        await app.StartAsync();
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var client = CreateClient(app, handler);
        var antiforgeryToken = await GetAntiforgeryTokenAsync(client);

        using var forbiddenRequest = new HttpRequestMessage(HttpMethod.Post, $"/cloud/api/v1/tenants/{forbiddenTenantId:D}/applications")
        {
            Content = JsonContent.Create(new CreateCloudApplicationRequest("My App", "Development")),
        };
        forbiddenRequest.Headers.Add("X-CSRF-TOKEN", antiforgeryToken);

        var forbiddenResponse = await client.SendAsync(forbiddenRequest);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResponse.StatusCode);
        Assert.Equal("application/problem+json", forbiddenResponse.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await forbiddenResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("forbidden", doc.RootElement.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
        }

        using var notFoundRequest = new HttpRequestMessage(HttpMethod.Post, $"/cloud/api/v1/tenants/{outsiderTenantId:D}/applications")
        {
            Content = JsonContent.Create(new CreateCloudApplicationRequest("My App", "Development")),
        };
        notFoundRequest.Headers.Add("X-CSRF-TOKEN", antiforgeryToken);

        var notFoundResponse = await client.SendAsync(notFoundRequest);
        Assert.Equal(HttpStatusCode.NotFound, notFoundResponse.StatusCode);
        Assert.Equal("application/problem+json", notFoundResponse.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await notFoundResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("not_found", doc.RootElement.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
        }
    }

    [Fact]
    public async Task MissingAntiforgeryToken_ReturnsTypedProblemDetailsWithTraceId()
    {
        var store = new StubTenantStore((_, _, _, _) => (null, false));
        await using var app = CreateApp(store, databaseConfigured: true);
        await app.StartAsync();
        using var client = CreateClient(app);

        var response = await client.PostAsJsonAsync(
            $"/cloud/api/v1/tenants/{Guid.NewGuid():D}/applications",
            new CreateCloudApplicationRequest("App", "Development"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_antiforgery", doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task ValidationAndPreconditionErrors_ReturnTypedProblemDetailsWithTraceId()
    {
        var store = new StubTenantStore((_, _, _, _) => (null, false));
        await using var app = CreateApp(store, databaseConfigured: true);
        await app.StartAsync();
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var client = CreateClient(app, handler);
        var antiforgeryToken = await GetAntiforgeryTokenAsync(client);

        using var invalidTenantRequest = new HttpRequestMessage(HttpMethod.Post, "/cloud/api/v1/tenants")
        {
            Content = JsonContent.Create(new CreateCloudTenantRequest("   ")),
        };
        invalidTenantRequest.Headers.Add("X-CSRF-TOKEN", antiforgeryToken);
        var validationResponse = await client.SendAsync(invalidTenantRequest);
        Assert.Equal(HttpStatusCode.BadRequest, validationResponse.StatusCode);
        Assert.Equal("application/problem+json", validationResponse.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await validationResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invalid_request", doc.RootElement.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
        }

        using var missingIfMatchRequest = new HttpRequestMessage(HttpMethod.Put, $"/cloud/api/v1/tenants/{Guid.NewGuid():D}/capabilities/text.classify")
        {
            Content = JsonContent.Create(new CloudCapabilitySelectionRequest(true)),
        };
        missingIfMatchRequest.Headers.Add("X-CSRF-TOKEN", antiforgeryToken);
        var preconditionResponse = await client.SendAsync(missingIfMatchRequest);
        Assert.Equal(HttpStatusCode.PreconditionRequired, preconditionResponse.StatusCode);
        Assert.Equal("application/problem+json", preconditionResponse.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await preconditionResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("precondition_required", doc.RootElement.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
        }
    }

    [Fact]
    public async Task UnconfiguredControlPlane_ReturnsProblemDetailsWithTraceId()
    {
        var store = new StubTenantStore((_, _, _, _) => (null, false));
        await using var app = CreateApp(store, databaseConfigured: false);
        await app.StartAsync();
        using var client = CreateClient(app);

        var response = await client.GetAsync("/cloud/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("service_unavailable", doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
    }

    private static WebApplication CreateApp(ICloudTenantStore tenantStore, bool databaseConfigured, string? connection = null, bool realCapabilities = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("CloudApi", policy => policy.RequireAuthenticatedUser());
        builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<CloudOperatorAccess>();
        builder.Services.AddDbContextFactory<CloudControlPlaneDbContext>(options => options.UseNpgsql(connection ?? "Host=127.0.0.1;Database=unused"));
        builder.Services.AddScoped<CloudReadinessService>();
        builder.Services.AddSingleton(tenantStore);
        builder.Services.AddScoped<CloudControlPlaneService>();
        if (realCapabilities)
        {
            builder.Services.AddScoped<ICloudCapabilityReader, EfCloudCapabilityReader>();
            builder.Services.AddScoped<ICloudCapabilitySelectionStore, EfCloudCapabilitySelectionStore>();
        }
        else
        {
            builder.Services.AddSingleton<ICloudCapabilityReader>(new EmptyCapabilityReader());
            builder.Services.AddSingleton<ICloudCapabilitySelectionStore>(new EmptyCapabilitySelectionStore());
        }
        builder.Services.AddScoped<CloudCapabilityService>();
        builder.Services.AddScoped<ICloudInvitationStore, EfCloudInvitationStore>();
        builder.Services.AddScoped<CloudInvitationService>();
        builder.Services.AddScoped<ICloudCredentialStore, EfCloudCredentialStore>();
        builder.Services.AddScoped<CloudCredentialService>();
        builder.Services.AddScoped<ICloudQuotaReader, EfCloudQuotaReader>();
        builder.Services.AddScoped<CloudQuotaQueryService>();
        builder.Services.AddScoped<ICloudUsageReader, EfCloudUsageReader>();
        builder.Services.AddScoped<CloudUsageQueryService>();
        builder.Services.AddScoped<ICloudUsageSummaryReader, EfCloudUsageSummaryReader>();
        builder.Services.AddScoped<CloudUsageSummaryService>();
        builder.Services.AddScoped<ICloudRegionPolicyStore, EfCloudRegionPolicyStore>();
        builder.Services.AddScoped<CloudRegionPolicyService>();
        builder.Services.AddScoped<ICloudInferenceModelPolicyStore, EfCloudInferenceModelPolicyStore>();
        builder.Services.AddScoped<CloudInferenceModelPolicyService>();
        builder.Services.AddScoped<CloudExternalInferenceApprovals>();
        builder.Services.AddScoped<ICloudCatalogRegionsStore, EfCloudCatalogRegionsStore>();
        builder.Services.AddScoped<CloudCatalogRegionsService>();
        builder.Services.AddScoped<CloudOperatorCatalogRegionsService>();
        builder.Services.AddScoped<ICloudCapabilityAvailabilityStore, EfCloudCapabilityAvailabilityStore>();
        builder.Services.AddScoped<CloudCapabilityAvailabilityService>();
        builder.Services.AddScoped<CloudOperatorCapabilityAvailabilityService>();
        builder.Services.AddScoped<ICloudQuotaAdministrationStore, EfCloudQuotaAdministrationStore>();
        builder.Services.AddScoped<CloudQuotaAdministration>();
        builder.Services.AddScoped<ICloudEntitlementAdministrationStore, EfCloudEntitlementAdministrationStore>();
        builder.Services.AddScoped<CloudEntitlementAdministration>();
        builder.Services.AddScoped<CloudOperatorEntitlementAdministration>();
        builder.Services.AddScoped<ICloudPrivacyObservationReader, EfCloudPrivacyObservationReader>();
        builder.Services.AddScoped<ICloudPrivacyCaseReader, EfCloudPrivacyCaseReader>();
        builder.Services.AddScoped<ICloudHostPrivacyObservationReader, CloudHostPrivacyObservationReader>();
        builder.Services.AddScoped<ICloudHostPrivacyCaseReader, CloudHostPrivacyObservationReader>();
        builder.Services.AddScoped<ICloudPrivacyStatisticsReader, EfCloudPrivacyStatisticsReader>();
        builder.Services.AddScoped<CloudPrivacyObservationService>();
        builder.Services.AddScoped<ICloudDeploymentStore, EfCloudDeploymentStore>();
        builder.Services.AddScoped<CloudDeploymentRegistry>();
        builder.Services.AddScoped<CloudOperatorDeploymentService>();
        builder.Services.AddCloudTranslationFeature();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapCloudControlPlaneEndpoints(TestIssuer, databaseConfigured);
        return app;
    }

    private static HttpClient CreateClient(WebApplication app, HttpMessageHandler? handler = null)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return handler is null
            ? new HttpClient { BaseAddress = new Uri(address) }
            : new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri(address) };
    }

    private static async Task<string> GetAntiforgeryTokenAsync(HttpClient client)
    {
        var response = await client.GetAsync("/cloud/api/v1/antiforgery");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("requestToken").GetString()!;
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers.ContainsKey("X-Test-Anonymous"))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "user-1", ClaimValueTypes.String, TestIssuer), new Claim(CloudIdentity.IssuerClaim, TestIssuer, ClaimValueTypes.String, "OpenConnect.Cloud")],
                "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class StubTenantStore(
        Func<CloudSubject, Guid, string, string, (CloudApplicationSummary? Application, bool Forbidden)> onCreateApp) : ICloudTenantStore
    {
        public Task<IReadOnlyList<CloudTenantSummary>> GetTenantsAsync(CloudSubject subject, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudTenantSummary>>([]);
        public Task<CloudTenantSummary> CreateTenantAsync(CloudSubject subject, string name, CancellationToken cancellationToken) =>
            Task.FromResult(new CloudTenantSummary(Guid.NewGuid(), name, "Owner", DateTimeOffset.UtcNow));
        public Task<IReadOnlyList<CloudMemberSummary>?> GetMembersAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudMemberSummary>?>(null);
        public Task<CloudMemberChangeResult> ChangeMemberAsync(CloudSubject actor, Guid tenantId, CloudSubject target, string? role, int expectedRevision, CancellationToken cancellationToken) =>
            Task.FromResult(new CloudMemberChangeResult("not_found"));
        public Task<IReadOnlyList<CloudApplicationSummary>?> GetApplicationsAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudApplicationSummary>?>(null);
        public Task<(CloudApplicationSummary? Application, bool Forbidden)> CreateApplicationAsync(CloudSubject subject, Guid tenantId, string name, string environment, CancellationToken cancellationToken) =>
            Task.FromResult(onCreateApp(subject, tenantId, name, environment));
    }

    private sealed class EmptyCapabilityReader : ICloudCapabilityReader
    {
        public Task<IReadOnlyList<CloudCapabilityDefinition>> GetCatalogAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudCapabilityDefinition>>([]);
        public Task<CloudCapabilitySnapshot?> GetTenantAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<CloudCapabilitySnapshot?>(null);
        public Task<CloudCapabilitySnapshot?> GetApplicationAsync(CloudSubject subject, Guid tenantId, Guid applicationId, CancellationToken cancellationToken) =>
            Task.FromResult<CloudCapabilitySnapshot?>(null);
    }

    private sealed class EmptyCapabilitySelectionStore : ICloudCapabilitySelectionStore
    {
        public Task<CloudCapabilitySelectionResult> ChangeAsync(
            CloudSubject actor, Guid tenantId, Guid? applicationId, string capabilityId, bool enabled,
            Func<string, bool> authorize, Func<CloudCapabilitySnapshot, CloudCapabilitySelectionResult> evaluate,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CloudCapabilitySelectionResult("not_found"));
    }
}
