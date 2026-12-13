using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

[Collection("Cloud PostgreSQL")]
public sealed class CloudDeploymentPostgresTests
{
    [Fact]
    public void MetaDeploymentRequiresDistinctProviderContractVersion()
    {
        var deployment = new CloudWorkerDeployment
        {
            Id = Guid.NewGuid(),
            CapabilityId = "inference.chat",
            EndpointReference = "meta-worker",
            Transport = "https-mtls",
            Region = "region-a",
            ContractVersion = CloudExternalInferenceApprovals.MetaContract,
            ModelId = CloudExternalInferenceApprovals.MetaModel,
            ModelRevision = "contract-1",
            ModelDigest = "sha256:" + new string('a', 64),
            ImageDigest = "sha256:" + new string('b', 64),
            ConcurrencyLimit = 1
        };
        Assert.True(CloudDeploymentRegistry.ValidDeployment(deployment));
        deployment.ContractVersion = "v1";
        Assert.False(CloudDeploymentRegistry.ValidDeployment(deployment));
        deployment.ContractVersion = CloudExternalInferenceApprovals.MetaContract;
        deployment.ModelId = "other";
        Assert.False(CloudDeploymentRegistry.ValidDeployment(deployment));
    }

    [CloudPostgresFact]
    public async Task InventorySupportsMultipleDeploymentsAndRevisionConflicts()
    {
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_TEST_DATABASE")).Options;
        IDbContextFactory<CloudControlPlaneDbContext> factory = new TestFactory(options);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        var capability = "test." + Guid.NewGuid().ToString("N");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Capabilities.Add(new CloudCapabilityDefinition { Id = capability, Name = "Test", Description = "Test", ContractVersion = "1", BillingUnit = "request", PlatformAvailability = "unavailable", Dependencies = "[]", Modalities = "[]", AllowedRegions = "[]" });
            await db.SaveChangesAsync();
        }
        var registry = new CloudDeploymentRegistry(new EfCloudDeploymentStore(factory, TimeProvider.System));
        CloudWorkerDeployment Deployment(string endpoint) => new()
        {
            Id = Guid.NewGuid(),
            CapabilityId = capability,
            EndpointReference = endpoint,
            Transport = "https-mtls",
            Region = "region-a",
            ContractVersion = "v1",
            ImageDigest = "sha256:" + new string('a', 64),
            ConcurrencyLimit = 10,
            Enabled = false
        };
        var actor = new CloudSubject("https://operator-issuer.example", "operator");
        var traceId = Guid.NewGuid().ToString("N");
        var first = Deployment("worker-a-" + Guid.NewGuid().ToString("N"));
        var second = Deployment("worker-b-" + Guid.NewGuid().ToString("N"));
        Assert.Equal("succeeded", await registry.PutAsync(actor, traceId, first, 0, CancellationToken.None));
        Assert.Equal("succeeded", await registry.PutAsync(actor, traceId, second, 0, CancellationToken.None));
        Assert.Equal(2, (await registry.ListAsync(capability, 0, 10, CancellationToken.None)).Count);
        Assert.Equal("conflict", await registry.PutAsync(actor, traceId, first, 0, CancellationToken.None));
        first.Enabled = true;
        Assert.Equal("succeeded", await registry.PutAsync(actor, traceId, first, 1, CancellationToken.None));
        Assert.Equal("conflict", await registry.PutAsync(actor, traceId, first, 1, CancellationToken.None));
        Assert.Equal(2, (await registry.ListAsync(capability, 0, 10, CancellationToken.None)).Single(x => x.Id == first.Id).Revision);
        var duplicate = Deployment(first.EndpointReference);
        Assert.Equal("conflict", await registry.PutAsync(actor, traceId, duplicate, 0, CancellationToken.None));
        var invalid = Deployment("https://attacker.example");
        Assert.Equal("invalid_request", await registry.PutAsync(actor, traceId, invalid, 0, CancellationToken.None));
        invalid.EndpointReference = "worker-c";
        invalid.ModelId = "model-without-digest";
        Assert.Equal("invalid_request", await registry.PutAsync(actor, traceId, invalid, 0, CancellationToken.None));
        var copies = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            (await registry.ListAsync(capability, 0, 10, CancellationToken.None)).Single(x => x.Id == first.Id)));
        var concurrentTrace = Guid.NewGuid().ToString("N");
        var competing = await Task.WhenAll(copies.Select(x => registry.PutAsync(actor, concurrentTrace, x, 2, CancellationToken.None)));
        Assert.Single(competing, x => x == "succeeded");
        Assert.Single(competing, x => x == "conflict");
        var badReference = Deployment("invalid-capability-" + Guid.NewGuid().ToString("N"));
        badReference.CapabilityId = "missing." + Guid.NewGuid().ToString("N");
        var failedTrace = Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<DbUpdateException>(() => registry.PutAsync(actor, failedTrace, badReference, 0, CancellationToken.None));
        await using (var db = await factory.CreateDbContextAsync())
        {
            var audit = await db.AuditEvents.Where(x => x.TraceId == traceId).ToListAsync();
            Assert.Equal(3, audit.Count(x => x.Outcome == "succeeded"));
            Assert.Equal(3, audit.Count(x => x.Outcome == "conflict"));
            Assert.Equal(2, audit.Count(x => x.Outcome == "invalid_request"));
            Assert.All(audit, x => { Assert.Equal(actor.Issuer, x.SubjectIssuer); Assert.Equal(actor.SubjectId, x.SubjectId); Assert.Equal("deployment.write", x.Action); });
            Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.TraceId == concurrentTrace));
            Assert.Equal("failed", (await db.AuditEvents.SingleAsync(x => x.TraceId == failedTrace)).Outcome);
            Assert.False(await db.WorkerDeployments.AnyAsync(x => x.Id == badReference.Id));
            await Assert.ThrowsAnyAsync<Exception>(() => db.AuditEvents.Where(x => x.TraceId == traceId).ExecuteDeleteAsync());
        }
        await VerifyOperatorHttpAsync(factory, capability);
    }

    private static async Task VerifyOperatorHttpAsync(IDbContextFactory<CloudControlPlaneDbContext> factory, string capability)
    {
        const string issuer = "https://operator-issuer.example";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Enabled"] = "true",
            ["OpenConnect:Cloud:Identity:Authority"] = issuer,
            ["OpenConnect:Cloud:Operators:0:Issuer"] = issuer,
            ["OpenConnect:Cloud:Operators:0:Subject"] = "operator"
        });
        builder.Services.AddSingleton(factory);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<CloudOperatorAccess>();
        builder.Services.AddScoped<ICloudDeploymentStore, EfCloudDeploymentStore>();
        builder.Services.AddScoped<CloudDeploymentRegistry>();
        builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        });
        builder.Services.AddAuthorization(options => options.AddPolicy("CloudApi", policy =>
        {
            policy.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme);
            policy.RequireAuthenticatedUser();
        }));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/test-sign-in/{subject}", async (string subject, HttpContext context) =>
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject, ClaimValueTypes.String, issuer)], CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        });
        app.MapGet("/test-antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
        app.MapGroup("/cloud/api/v1").RequireAuthorization("CloudApi").MapCloudDeploymentEndpoints();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address) };
        var path = $"/cloud/api/v1/operator/deployments?capability={capability}&limit=1";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        await client.GetAsync("/test-sign-in/ordinary-user");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        var deploymentId = Guid.NewGuid();
        var writePath = $"/cloud/api/v1/operator/deployments/{deploymentId}";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync(writePath, null)).StatusCode);
        await client.GetAsync("/test-sign-in/operator");
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("nextOffset", json);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/cloud/api/v1/operator/deployments?capability=https://example.com")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync(writePath, null)).StatusCode);
        using var tokenJson = JsonDocument.Parse(await client.GetStringAsync("/test-antiforgery"));
        var token = tokenJson.RootElement.GetProperty("token").GetString()!;
        var payload = new
        {
            capabilityId = capability,
            endpointReference = "http-test-" + Guid.NewGuid().ToString("N"),
            transport = "https-mtls",
            region = "region-a",
            contractVersion = "v1",
            imageDigest = "sha256:" + new string('b', 64),
            concurrencyLimit = 2,
            enabled = false
        };
        var trace = Guid.NewGuid().ToString("N");
        HttpRequestMessage Write(string revision)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, writePath) { Content = JsonContent.Create(payload) };
            request.Headers.Add("If-Match", $"\"{revision}\"");
            request.Headers.Add("X-CSRF-TOKEN", token);
            request.Headers.Add("traceparent", $"00-{trace}-0123456789abcdef-01");
            return request;
        }
        using (var request = Write("0"))
        {
            var created = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);
            Assert.Equal("\"1\"", created.Headers.ETag?.ToString());
        }
        using (var request = Write("0"))
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(request)).StatusCode);
        using (var request = Write("1"))
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);
        using (var request = Write("2"))
        {
            request.Content = new StringContent("{\"enabled\":false,\"Enabled\":true}", System.Text.Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);
        }
        using (var request = Write("2"))
        {
            request.Content = new StringContent(new string('x', 8193), System.Text.Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);
        }
        await using var db = await factory.CreateDbContextAsync();
        var events = await db.AuditEvents.Where(x => x.ResourceId == deploymentId.ToString("D")).ToListAsync();
        Assert.Contains(events, x => x.Outcome == "forbidden" && x.ActorRole == "AuthenticatedUser");
        Assert.Contains(events, x => x.Outcome == "invalid_request");
        Assert.Equal(2, events.Count(x => x.Outcome == "succeeded" && x.TraceId == trace));
        Assert.Contains(events, x => x.Outcome == "conflict" && x.TraceId == trace);
    }

    private sealed class TestFactory(DbContextOptions<CloudControlPlaneDbContext> options) : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => new(options);
    }
}
