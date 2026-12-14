using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudApplicationGrantAuthorityTests
{
    [Fact]
    public async Task ChecksExactGrantAndCurrentMembershipAcrossContexts()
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
                """);
        }
        var clock = new Clock();
        var tenant = Guid.NewGuid();
        var application = Guid.NewGuid();
        var principal = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        var expires = clock.Now.AddMinutes(5).ToUnixTimeSeconds();
        await using (var seed = new CloudControlPlaneDbContext(options))
        {
            seed.Applications.Add(new CloudApplication { Id = application, TenantId = tenant, Name = "app", Environment = "Production", CreatedAt = clock.Now });
            seed.Memberships.Add(new CloudMembership { TenantId = tenant, SubjectIssuer = "issuer", SubjectId = "subject", Role = "Owner", Revision = 1, CreatedAt = clock.Now });
            seed.ApplicationPrincipals.Add(new CloudApplicationPrincipal
            {
                TenantId = tenant,
                ApplicationId = application,
                PrincipalId = principal,
                SubjectIssuer = "issuer",
                SubjectId = "subject",
                SubjectHash = CloudIdentityFingerprint.Compute(new CloudSubject("issuer", "subject"))
            });
            seed.ApplicationGrants.Add(new CloudApplicationGrant
            {
                TenantId = tenant,
                ApplicationId = application,
                TokenId = "token",
                PrincipalId = principal,
                SubjectIssuer = "issuer",
                SubjectId = "subject",
                MembershipRevision = 1,
                Scope = "docs.assistant",
                ExpiresAtUnix = expires
            });
            await seed.SaveChangesAsync();
        }
        var authority = new CloudApplicationGrantAuthority(new Factory(options), clock);
        var check = new CloudApplicationGrantCheck(tenant, application, principal, "token", "docs.assistant", null, expires);
        var target = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var device = "01ARZ3NDEKTSV4RRFFQ69G5FAX";
        var deviceCheck = check with { TokenId = "device-token", Scope = "messaging.device", DeviceId = device };
        await using (var seed = new CloudControlPlaneDbContext(options))
        {
            seed.Memberships.Add(new CloudMembership { TenantId = tenant, SubjectIssuer = "issuer", SubjectId = "recipient", Role = "Administrator", Revision = 1, CreatedAt = clock.Now });
            seed.ApplicationPrincipals.Add(new CloudApplicationPrincipal
            {
                TenantId = tenant,
                ApplicationId = application,
                PrincipalId = target,
                SubjectIssuer = "issuer",
                SubjectId = "recipient",
                SubjectHash = CloudIdentityFingerprint.Compute(new CloudSubject("issuer", "recipient"))
            });
            seed.ApplicationGrants.Add(new CloudApplicationGrant
            {
                TenantId = tenant,
                ApplicationId = application,
                TokenId = "device-token",
                PrincipalId = principal,
                SubjectIssuer = "issuer",
                SubjectId = "subject",
                MembershipRevision = 1,
                Scope = "messaging.device",
                DeviceId = device,
                ExpiresAtUnix = expires
            });
            await seed.SaveChangesAsync();
        }
        Assert.True(await authority.IsMessagingRecipientAsync(deviceCheck, target, default));
        using (var key = RSA.Create(2048))
        {
            var certificateRequest = new CertificateRequest("CN=host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, false));
            using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
            var trust = new CloudGatewayClientTrust([Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256))]);
            using var services = new ServiceCollection().AddSingleton(authority).BuildServiceProvider();
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Scheme = "https";
            context.Connection.ClientCertificate = certificate;
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { grant = deviceCheck, targetPrincipalId = target }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleMessagingRecipientAsync(context, trust, true, default)).StatusCode);
        }
        Assert.False(await authority.IsMessagingRecipientAsync(check, target, default));
        Assert.False(await authority.IsMessagingRecipientAsync(deviceCheck with { ApplicationId = Guid.NewGuid() }, target, default));
        Assert.False(await authority.IsMessagingRecipientAsync(deviceCheck, "invalid", default));
        await using (var revoke = new CloudControlPlaneDbContext(options))
        {
            (await revoke.ApplicationGrants.SingleAsync(grant => grant.TokenId == "device-token")).Revoked = true;
            await revoke.SaveChangesAsync();
        }
        Assert.False(await authority.IsMessagingRecipientAsync(deviceCheck, target, default));
        await using (var update = new CloudControlPlaneDbContext(options))
        {
            (await update.ApplicationGrants.SingleAsync(grant => grant.TokenId == "device-token")).Revoked = false;
            (await update.Memberships.SingleAsync(member => member.SubjectId == "recipient")).Role = "BillingReader";
            await update.SaveChangesAsync();
        }
        Assert.False(await authority.IsMessagingRecipientAsync(deviceCheck, target, default));
        await using (var cleanup = new CloudControlPlaneDbContext(options))
        {
            cleanup.ApplicationGrants.Remove(await cleanup.ApplicationGrants.SingleAsync(grant => grant.TokenId == "device-token"));
            cleanup.ApplicationPrincipals.Remove(await cleanup.ApplicationPrincipals.SingleAsync(item => item.PrincipalId == target));
            cleanup.Memberships.Remove(await cleanup.Memberships.SingleAsync(member => member.SubjectId == "recipient"));
            await cleanup.SaveChangesAsync();
        }
        Assert.False(await authority.IsMessagingRecipientAsync(deviceCheck, target, default));
        Assert.True(await authority.IsAuthorizedAsync(check, default));
        Assert.False(await authority.IsStepUpAuthorizedAsync(check, default));
        await using (var evidenceWriter = new CloudControlPlaneDbContext(options))
        {
            (await evidenceWriter.ApplicationGrants.SingleAsync()).StrongAuthenticatedAtUnix = clock.Now.ToUnixTimeSeconds();
            await evidenceWriter.SaveChangesAsync();
        }
        Assert.True(await authority.IsStepUpAuthorizedAsync(check, default));
        await using (var staleWriter = new CloudControlPlaneDbContext(options))
        {
            (await staleWriter.ApplicationGrants.SingleAsync()).StrongAuthenticatedAtUnix = clock.Now.AddMinutes(-6).ToUnixTimeSeconds();
            await staleWriter.SaveChangesAsync();
        }
        Assert.True(await authority.IsAuthorizedAsync(check, default));
        Assert.False(await authority.IsStepUpAuthorizedAsync(check, default));
        await using (var currentWriter = new CloudControlPlaneDbContext(options))
        {
            (await currentWriter.ApplicationGrants.SingleAsync()).StrongAuthenticatedAtUnix = clock.Now.ToUnixTimeSeconds();
            await currentWriter.SaveChangesAsync();
        }
        var delegated = new CloudDelegatedCredentialAuthority(new Factory(options), authority, clock);
        var credential = new CloudCredential
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            ApplicationId = application,
            Environment = "Production",
            KeyHash = new byte[32],
            Fingerprint = "fingerprint",
            Scopes = "[\"inference.chat\"]",
            IssuedAt = clock.Now,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expires),
            DelegatedGrantTokenId = "token",
            DelegatedTaskId = "01ARZ3NDEKTSV4RRFFQ69G5FAV"
        };
        Assert.True(await delegated.IsAuthorizedAsync(credential, default));
        credential.DelegatedTaskId = "invalid";
        Assert.False(await delegated.IsAuthorizedAsync(credential, default));
        credential.DelegatedTaskId = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        credential.ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expires + 1);
        Assert.False(await delegated.IsAuthorizedAsync(credential, default));
        credential.ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expires).AddMilliseconds(1);
        Assert.False(await delegated.IsAuthorizedAsync(credential, default));
        credential.ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expires);
        await using (var collision = new CloudControlPlaneDbContext(options))
        {
            collision.ApplicationPrincipals.Add(new CloudApplicationPrincipal
            {
                TenantId = tenant,
                ApplicationId = Guid.NewGuid(),
                PrincipalId = principal,
                SubjectIssuer = "other",
                SubjectId = "other",
                SubjectHash = CloudIdentityFingerprint.Compute(new CloudSubject("other", "other"))
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => collision.SaveChangesAsync());
        }
        using (var key = RSA.Create(2048))
        {
            var certificateRequest = new CertificateRequest("CN=host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, false));
            using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
            var trust = new CloudGatewayClientTrust([Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256))]);
            using var services = new ServiceCollection().AddSingleton(authority).BuildServiceProvider();
            DefaultHttpContext Context(string body)
            {
                var context = new DefaultHttpContext { RequestServices = services };
                context.Request.Scheme = "https";
                context.Connection.ClientCertificate = certificate;
                context.Request.ContentType = "application/json";
                context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                return context;
            }
            var json = JsonSerializer.Serialize(check, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var accepted = await CloudApplicationGrantEndpoints.HandleAsync(Context(json), trust, true, default);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(accepted).StatusCode);
            var stepUp = await CloudApplicationGrantEndpoints.HandleAsync(Context(json), trust, true, default, requireStepUp: true);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(stepUp).StatusCode);
            var untrusted = Context(json);
            untrusted.Connection.ClientCertificate = null;
            Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleAsync(untrusted, trust, true, default)).StatusCode);
            Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleAsync(untrusted, trust, true, default, requireStepUp: true)).StatusCode);
            Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleReadinessAsync(untrusted, trust, true, default)).StatusCode);
            Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleDelegationAsync(untrusted, trust, true, default)).StatusCode);
            Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleReadinessAsync(Context(json), trust, false, default)).StatusCode);
            Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleReadinessAsync(Context(json), trust, true, default)).StatusCode);
            var duplicate = Context("{\"tenantId\":\"" + tenant + "\",\"TENANTID\":\"" + tenant + "\"}");
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleAsync(duplicate, trust, true, default)).StatusCode);
            var nestedDuplicate = Context("{\"grant\":{\"tenantId\":\"" + tenant + "\",\"TENANTID\":\"" + tenant + "\"},\"taskId\":\"01ARZ3NDEKTSV4RRFFQ69G5FAV\"}");
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleDelegationAsync(nestedDuplicate, trust, true, default)).StatusCode);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleMessagingRecipientAsync(nestedDuplicate, trust, true, default)).StatusCode);
            Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleMessagingRecipientAsync(untrusted, trust, true, default)).StatusCode);
            var recipientRequest = JsonSerializer.Serialize(new { grant = deviceCheck, targetPrincipalId = target }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleMessagingRecipientAsync(Context(recipientRequest), trust, true, default)).StatusCode);
            var wrong = Context(JsonSerializer.Serialize(check with { ApplicationId = Guid.NewGuid() }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await CloudApplicationGrantEndpoints.HandleAsync(wrong, trust, true, default)).StatusCode);
        }
        foreach (var changed in new[] { check with { TenantId = Guid.NewGuid() }, check with { ApplicationId = Guid.NewGuid() },
            check with { PrincipalId = "01ARZ3NDEKTSV4RRFFQ69G5FAW" }, check with { TokenId = "other" },
            check with { Scope = "voice" }, check with { DeviceId = "device" }, check with { ExpiresAtUnix = expires + 1 } })
            Assert.False(await authority.IsAuthorizedAsync(changed, default));
        await using (var update = new CloudControlPlaneDbContext(options))
        {
            var member = await update.Memberships.SingleAsync();
            member.Revision++;
            await update.SaveChangesAsync();
        }
        Assert.False(await authority.IsAuthorizedAsync(check, default));
        Assert.False(await delegated.IsAuthorizedAsync(credential, default));
        await using (var update = new CloudControlPlaneDbContext(options))
        {
            var member = await update.Memberships.SingleAsync();
            member.Revision = 1;
            member.Role = "BillingReader";
            await update.SaveChangesAsync();
        }
        Assert.False(await authority.IsAuthorizedAsync(check, default));
        await using (var update = new CloudControlPlaneDbContext(options))
        {
            (await update.Memberships.SingleAsync()).Role = "Owner";
            (await update.ApplicationGrants.SingleAsync()).Revoked = true;
            await update.SaveChangesAsync();
        }
        Assert.False(await authority.IsAuthorizedAsync(check, default));
        await using (var update = new CloudControlPlaneDbContext(options))
        {
            (await update.ApplicationGrants.SingleAsync()).Revoked = false;
            await update.SaveChangesAsync();
        }
        Assert.True(await authority.IsAuthorizedAsync(check, default));
        clock.Now = clock.Now.AddMinutes(6);
        Assert.False(await authority.IsAuthorizedAsync(check, default));
    }

    private sealed class Factory(DbContextOptions<CloudControlPlaneDbContext> options) : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => new(options);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
