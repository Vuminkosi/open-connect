using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Services;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudApplicationGrantIssuerTests
{
    [Fact]
    public async Task IssuesShortLivedApplicationBoundGrantsAndReusesPrincipal()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>().UseSqlite(connection).Options;
        await using (var setup = new CloudControlPlaneDbContext(options))
        {
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE TABLE applications ("Id" TEXT NOT NULL, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL, "Environment" TEXT NOT NULL, "CreatedAt" TEXT NOT NULL, PRIMARY KEY ("Id"));
                CREATE TABLE memberships ("TenantId" TEXT NOT NULL, "SubjectIssuer" TEXT NOT NULL, "SubjectId" TEXT NOT NULL, "Role" TEXT NOT NULL, "Revision" INTEGER NOT NULL, "CreatedAt" TEXT NOT NULL, PRIMARY KEY ("TenantId", "SubjectIssuer", "SubjectId"));
                CREATE TABLE application_principals ("TenantId" TEXT NOT NULL, "PrincipalId" TEXT NOT NULL, "ApplicationId" TEXT NOT NULL, "SubjectIssuer" TEXT NOT NULL, "SubjectId" TEXT NOT NULL, "SubjectHash" TEXT NOT NULL, PRIMARY KEY ("TenantId", "PrincipalId"), UNIQUE ("TenantId", "ApplicationId", "SubjectHash"));
                CREATE TABLE application_grants ("TenantId" TEXT NOT NULL, "ApplicationId" TEXT NOT NULL, "TokenId" TEXT NOT NULL, "PrincipalId" TEXT NOT NULL, "SubjectIssuer" TEXT NOT NULL, "SubjectId" TEXT NOT NULL, "MembershipRevision" INTEGER NOT NULL, "Scope" TEXT NOT NULL, "DeviceId" TEXT, "ExpiresAtUnix" INTEGER NOT NULL, "StrongAuthenticatedAtUnix" INTEGER, "Revoked" INTEGER NOT NULL, PRIMARY KEY ("TenantId", "ApplicationId", "TokenId"));
                CREATE TABLE audit_events ("Id" TEXT NOT NULL PRIMARY KEY, "TenantId" TEXT, "SubjectIssuer" TEXT NOT NULL, "SubjectId" TEXT NOT NULL, "ActorRole" TEXT NOT NULL, "Action" TEXT NOT NULL, "ResourceId" TEXT, "Outcome" TEXT NOT NULL, "TraceId" TEXT, "OccurredAt" TEXT NOT NULL);
                """);
        }
        var tenant = Guid.NewGuid();
        var application = Guid.NewGuid();
        var otherApplication = Guid.NewGuid();
        var subject = new CloudSubject("https://issuer.example.test", "subject");
        var clock = new Clock();
        await using (var seed = new CloudControlPlaneDbContext(options))
        {
            seed.Applications.Add(new CloudApplication { Id = application, TenantId = tenant, Name = "app", Environment = "Production", CreatedAt = clock.Now });
            seed.Applications.Add(new CloudApplication { Id = otherApplication, TenantId = tenant, Name = "other", Environment = "Production", CreatedAt = clock.Now });
            seed.Memberships.Add(new CloudMembership
            {
                TenantId = tenant,
                SubjectIssuer = subject.Issuer,
                SubjectId = subject.SubjectId,
                Role = "Owner",
                Revision = 1,
                CreatedAt = clock.Now
            });
            await seed.SaveChangesAsync();
        }
        var key = Encoding.UTF8.GetBytes("a-unique-signing-key-at-least-32-bytes");
        using var issuer = new CloudApplicationGrantIssuer(new Factory(options), clock, key);
        var first = await issuer.IssueAsync(subject, tenant, application, default, clock.Now.ToUnixTimeSeconds());
        var second = await issuer.IssueAsync(subject, tenant, application, default, clock.Now.AddMinutes(-6).ToUnixTimeSeconds());
        var other = await issuer.IssueAsync(subject, tenant, otherApplication, default);
        Assert.Equal("succeeded", first.Status);
        Assert.Equal("succeeded", second.Status);
        Assert.Equal("succeeded", other.Status);
        Assert.NotEqual(first.Token, second.Token);
        Assert.True(first.ExpiresAtUtc > clock.Now && first.ExpiresAtUtc <= clock.Now.AddMinutes(10));
        var wire = Verify(first.Token!, key);
        Assert.Equal(tenant.ToString("D"), wire.GetProperty("CloudTenantId").GetString());
        Assert.Equal(application.ToString("D"), wire.GetProperty("ApplicationId").GetString());
        Assert.Equal("docs.assistant", wire.GetProperty("Scope").GetString());
        var principal = wire.GetProperty("PrincipalId").GetString();
        Assert.Equal(principal, Verify(second.Token!, key).GetProperty("PrincipalId").GetString());
        Assert.NotEqual(principal, Verify(other.Token!, key).GetProperty("PrincipalId").GetString());
        var deviceId = OpenConnect.Abstractions.Ulid.NewUlid().ToString();
        var deviceGrant = await issuer.IssueDeviceAsync(tenant, application, principal!, deviceId, default);
        Assert.Equal("succeeded", deviceGrant.Status);
        Assert.True(deviceGrant.ExpiresAtUtc > clock.Now && deviceGrant.ExpiresAtUtc <= clock.Now.AddMinutes(5));
        var deviceWire = Verify(deviceGrant.Token!, key);
        Assert.Equal("messaging.device", deviceWire.GetProperty("Scope").GetString());
        Assert.Equal(deviceId, deviceWire.GetProperty("DeviceId").GetString());
        Assert.Equal(principal, deviceWire.GetProperty("PrincipalId").GetString());
        Assert.Equal("not_found", (await issuer.IssueDeviceAsync(tenant, otherApplication, principal!, deviceId, default)).Status);
        Assert.Equal("invalid_request", (await issuer.IssueDeviceAsync(tenant, application, principal!, "invalid", default)).Status);
        using (var rsa = RSA.Create(2048))
        {
            var certRequest = new CertificateRequest("CN=host", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            certRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, false));
            using var certificate = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
            var trust = new CloudGatewayClientTrust([Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256))]);
            using var services = new ServiceCollection().AddSingleton(issuer).BuildServiceProvider();
            DefaultHttpContext Request(string body, bool trusted = true)
            {
                var context = new DefaultHttpContext { RequestServices = services };
                context.Request.Scheme = "https";
                context.Request.ContentType = "application/json";
                context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                if (trusted)
                    context.Connection.ClientCertificate = certificate;
                return context;
            }
            var payload = JsonSerializer.Serialize(new { tenantId = tenant, applicationId = application, principalId = principal, deviceId });
            var denied = await CloudApplicationGrantEndpoints.HandleDeviceGrantAsync(Request(payload, false), trust, true, default);
            Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(denied).StatusCode);
            var duplicate = Request("{\"tenantId\":\"" + tenant + "\",\"TENANTID\":\"" + tenant + "\"}");
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleDeviceGrantAsync(duplicate, trust, true, default)).StatusCode);
            var acceptedContext = Request(payload);
            var accepted = await CloudApplicationGrantEndpoints.HandleDeviceGrantAsync(acceptedContext, trust, true, default);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(accepted).StatusCode);
            Assert.Equal("no-store", acceptedContext.Response.Headers.CacheControl.ToString());
        }
        await using (var evidence = new CloudControlPlaneDbContext(options))
        {
            var firstId = wire.GetProperty("Tid").GetString();
            var secondId = Verify(second.Token!, key).GetProperty("Tid").GetString();
            Assert.Equal(clock.Now.ToUnixTimeSeconds(), (await evidence.ApplicationGrants.SingleAsync(x => x.TokenId == firstId)).StrongAuthenticatedAtUnix);
            Assert.Null((await evidence.ApplicationGrants.SingleAsync(x => x.TokenId == secondId)).StrongAuthenticatedAtUnix);
        }
        var authority = new CloudApplicationGrantAuthority(new Factory(options), clock);
        var deviceCheck = new CloudApplicationGrantCheck(tenant, application, principal!,
            deviceWire.GetProperty("Tid").GetString()!, "messaging.device", deviceId, deviceWire.GetProperty("Exp").GetInt64());
        Assert.True(await authority.IsAuthorizedAsync(deviceCheck, default));
        Assert.False(await authority.IsStepUpAuthorizedAsync(deviceCheck, default));
        Assert.False(await authority.IsAuthorizedAsync(deviceCheck with { DeviceId = OpenConnect.Abstractions.Ulid.NewUlid().ToString() }, default));
        Assert.True(await authority.IsAuthorizedAsync(new CloudApplicationGrantCheck(tenant, application, principal!,
            wire.GetProperty("Tid").GetString()!, "docs.assistant", null, wire.GetProperty("Exp").GetInt64()), default));
        var authentication = new TestAuthentication(subject.SubjectId);
        using var assistant = new DocumentationAssistantGrantSession(authentication, subject.Issuer, clock,
            (actor, tenantId, applicationId, cancellation) => issuer.IssueAsync(actor, tenantId, applicationId, cancellation));
        await assistant.SelectAsync(tenant, application);
        var assistantWire = Verify(await assistant.GetTokenAsync(), key);
        Assert.Equal(principal, assistantWire.GetProperty("PrincipalId").GetString());
        var assistantCheck = new CloudApplicationGrantCheck(tenant, application, principal!,
            assistantWire.GetProperty("Tid").GetString()!, "docs.assistant", null, assistantWire.GetProperty("Exp").GetInt64());
        Assert.True(await authority.IsAuthorizedAsync(assistantCheck, default));
        Assert.Equal("not_found", (await issuer.IssueAsync(new CloudSubject(subject.Issuer, "other"), tenant, application, default)).Status);
        Assert.Equal("not_found", (await issuer.IssueAsync(subject, tenant, Guid.NewGuid(), default)).Status);
        await using (var update = new CloudControlPlaneDbContext(options))
        {
            var member = await update.Memberships.SingleAsync();
            member.Role = "BillingReader";
            member.Revision++;
            await update.SaveChangesAsync();
        }
        Assert.Equal("forbidden", (await issuer.IssueAsync(subject, tenant, application, default)).Status);
        Assert.Equal("forbidden", (await issuer.IssueDeviceAsync(tenant, application, principal!, deviceId, default)).Status);
        Assert.False(await authority.IsAuthorizedAsync(deviceCheck, default));
        Assert.False(await authority.IsAuthorizedAsync(assistantCheck, default));
        Assert.False(await authority.IsAuthorizedAsync(new CloudApplicationGrantCheck(tenant, application, principal!,
            wire.GetProperty("Tid").GetString()!, "docs.assistant", null, wire.GetProperty("Exp").GetInt64()), default));
        await using var verify = new CloudControlPlaneDbContext(options);
        Assert.Equal(6, await verify.ApplicationGrants.CountAsync());
        Assert.Equal(6, await verify.AuditEvents.CountAsync());
        Assert.DoesNotContain(await verify.AuditEvents.ToListAsync(), audit => audit.ResourceId == first.Token);
    }

    private static JsonElement Verify(string token, byte[] key)
    {
        var parts = token.Split('.');
        Assert.Equal(2, parts.Length);
        var signature = Decode(parts[1]);
        Assert.True(CryptographicOperations.FixedTimeEquals(signature, HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(parts[0]))));
        using var document = JsonDocument.Parse(Decode(parts[0]));
        return document.RootElement.Clone();
    }

    private static byte[] Decode(string encoded)
    {
        var value = encoded.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '='));
    }

    private sealed class Factory(DbContextOptions<CloudControlPlaneDbContext> options) : IDbContextFactory<CloudControlPlaneDbContext>
    { public CloudControlPlaneDbContext CreateDbContext() => new(options); }

    private sealed class TestAuthentication(string subject) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject), new Claim(CloudIdentity.IssuerClaim, "https://issuer.example.test", ClaimValueTypes.String, "OpenConnect.Cloud")], "test"))));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
