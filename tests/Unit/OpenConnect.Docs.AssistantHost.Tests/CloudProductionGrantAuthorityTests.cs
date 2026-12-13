using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Core.Messaging;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class CloudProductionGrantAuthorityTests
{
    [Fact]
    public async Task TransactionalEnrollmentIssuesAndRotatesCloudValidatedDeviceGrants()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var app = Guid.NewGuid().ToString("D");
        var exchange = new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", new InMemoryIdentityRevocationStore());
        var expiry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds());
        using var http = Client(request => request.RequestUri!.AbsolutePath.EndsWith("/device-grants", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { token = exchange.IssueToken(cloud, app, principal, "messaging.device", expiry, device.Value.ToString()), expiresAt = expiry }))
            : Json(HttpStatusCode.OK, "{\"authorized\":true}"));
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, new ProductionDeviceStateReader(store));
        var issuer = new ProductionMobileTokenIssuer(new CloudDeviceGrantClient(http, exchange, authority, TimeProvider.System), store,
            Options.Create(new MessagingHostingOptions { Audience = "mobile" }), TimeProvider.System);
        var inner = new DeviceEnrollmentCoordinator(store, new AllowEnrollment(), issuer, new MessagingCryptoEnvelopeService());
        var coordinator = new ProductionAtomicEnrollmentCoordinator(inner, store, db, TimeProvider.System);
        var (publicKey, privateKey) = MessagingCryptoEnvelopeService.GenerateDeviceKeyPair();
        var enrollment = await coordinator.InitiateEnrollmentAsync(tenant, app, principal, "issuer", "subject", new Uri("https://gateway.example/"));
        var challenge = DeviceEnrollmentCoordinator.BuildClaimChallengeBytes(enrollment.Record.EnrollmentId, enrollment.Record.TokenHashSha256, device);
        var claimed = await coordinator.ClaimEnrollmentAsync(enrollment.PlaintextEnrollmentToken, device, publicKey, "phone", DevicePlatform.Android,
            MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, challenge));
        await coordinator.ApproveEnrollmentAsync(tenant, app, principal, claimed.EnrollmentId);
        var proof = MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, Convert.FromBase64String(claimed.ChallengeNonceBase64!));
        var initial = await coordinator.CompleteEnrollmentAsync(tenant, claimed.EnrollmentId, device, proof, "mobile");
        Assert.True(exchange.TryValidate(initial.AccessToken, out var grant));
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/openconnect/v1/messaging/conversations";
        Assert.True(await authority.IsAuthorizedAsync(grant!, context, default));
        var rotated = await coordinator.RotateRefreshTokenAsync(initial.RefreshToken, device);
        Assert.NotEqual(initial.RefreshToken, rotated.RefreshToken);
        Assert.Equal(initial.RefreshTokenExpiresAt, rotated.RefreshTokenExpiresAt);
        await coordinator.RevokeDeviceAsync(tenant, app, principal, device);
        Assert.False(await authority.IsAuthorizedAsync(grant!, context, default));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await coordinator.RotateRefreshTokenAsync(rotated.RefreshToken, device));
    }

    private sealed class AllowEnrollment : IDeviceEnrollmentAuthorizer
    {
        public ValueTask<MessagingAuthorizationDecision> AuthorizeInitiateAsync(TenantId tenant, string app, PrincipalId principal, CancellationToken cancellationToken = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeConfirmAsync(TenantId tenant, string app, PrincipalId principal, EnrollmentId enrollment, CancellationToken cancellationToken = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeRevokeAsync(TenantId tenant, string app, PrincipalId principal, DeviceId device, CancellationToken cancellationToken = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
    }

    [Fact]
    public async Task RecipientResolverRechecksProductionAuthorizerAndPersistedDevice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var grant = Grant() with { Scope = "messaging.device", DeviceId = Ulid.NewUlid().ToString() };
        var device = new DeviceId(Ulid.Parse(grant.DeviceId!));
        var now = DateTimeOffset.UtcNow;
        var deviceStore = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var deviceRecord = new DeviceRecord(grant.HostTenantId, grant.ApplicationId, grant.PrincipalId, device,
            DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now);
        await deviceStore.UpsertDeviceAsync(deviceRecord);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/messaging/conversations";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("cloud_tenant_id", grant.CloudTenantId.ToString("D")), new Claim("tenant_id", grant.HostTenantId.Value.ToString()),
            new Claim("application_id", grant.ApplicationId), new Claim(ClaimTypes.NameIdentifier, grant.PrincipalId.Value.ToString()),
            new Claim("device_id", grant.DeviceId!), new Claim("token_id", grant.TokenId), new Claim("scope", grant.Scope),
            new Claim("exp", grant.ExpiresAtUtc.ToUnixTimeSeconds().ToString())], ProductionAuthenticationHandler.SchemeName));
        using var http = Client(_ => Json(HttpStatusCode.OK, "{\"authorized\":true}"));
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, new ProductionDeviceStateReader(deviceStore));
        var revocations = new ResolverRevocations();
        var accessor = new HttpContextAccessor { HttpContext = context };
        var authorizer = new ProductionMessagingAuthorizer(accessor, authority, revocations,
            new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", revocations),
            new EfMessagingConversationStore<OpenConnectDbContext>(db), TimeProvider.System);
        var resolver = new ProductionMessagingRecipientResolver(accessor, authorizer, authority);
        var validator = new ProductionMessagingRealtimeCredentialValidator(authority, revocations,
            new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", revocations), TimeProvider.System);
        var target = new PrincipalId(Ulid.NewUlid());
        Assert.Equal(target, (await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target))?.PrincipalId);
        Assert.True(await validator.IsAuthorizedAsync(context.User));
        var identity = (ClaimsIdentity)context.User.Identity!;
        var duplicate = new Claim("token_id", grant.TokenId);
        identity.AddClaim(duplicate);
        Assert.Null(await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target));
        Assert.False(await validator.IsAuthorizedAsync(context.User));
        identity.RemoveClaim(identity.FindAll("token_id").Last());
        revocations.Revoked = true;
        Assert.False(await validator.IsAuthorizedAsync(context.User));
        revocations.Revoked = false;
        await deviceStore.UpsertDeviceAsync(deviceRecord with { Status = DeviceStatus.Revoked, RevokedAt = now });
        Assert.Null(await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target));
        Assert.False(await validator.IsAuthorizedAsync(context.User));
    }

    private sealed class ResolverRevocations : ISharedIdentityRevocationStore
    {
        public bool Revoked { get; set; }
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => Revoked;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) { }
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) { }
    }

    [Fact]
    public async Task RecipientResolverUsesBoundDeviceIdentityAndFailsClosed()
    {
        var grant = Grant() with { Scope = "messaging.device", DeviceId = Ulid.NewUlid().ToString() };
        var target = new PrincipalId(Ulid.NewUlid());
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/messaging/conversations";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("cloud_tenant_id", grant.CloudTenantId.ToString("D")), new Claim("tenant_id", grant.HostTenantId.Value.ToString()),
            new Claim("application_id", grant.ApplicationId), new Claim(ClaimTypes.NameIdentifier, grant.PrincipalId.Value.ToString()),
            new Claim("device_id", grant.DeviceId!), new Claim("token_id", grant.TokenId), new Claim("scope", grant.Scope),
            new Claim("exp", grant.ExpiresAtUtc.ToUnixTimeSeconds().ToString())], ProductionAuthenticationHandler.SchemeName));
        var authorizer = new ResolverAuthorizer();
        var state = new DeviceState { Active = true };
        using var http = Client(_ => Json(HttpStatusCode.OK, "{\"authorized\":true}"));
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, state);
        var resolver = new ProductionMessagingRecipientResolver(new HttpContextAccessor { HttpContext = context }, authorizer, authority);
        var result = await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target);
        Assert.Equal(target, result?.PrincipalId);
        Assert.Equal(2, authorizer.Calls);
        Assert.Null(await resolver.ResolveHumanAsync(CloudTenantIdentity.ToHostTenantId(Guid.NewGuid()), grant.ApplicationId, target));
        Assert.Null(await resolver.ResolveHumanAsync(grant.HostTenantId, Guid.NewGuid().ToString("D"), target));
        Assert.Null(await resolver.ResolveAgentAsync(grant.HostTenantId, grant.ApplicationId, new AgentId("agent")));
        authorizer.Allowed = false;
        Assert.Null(await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target));
        authorizer.Allowed = true;
        state.Active = false;
        Assert.Null(await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await resolver.ResolveHumanAsync(grant.HostTenantId, grant.ApplicationId, target, canceled.Token));
    }

    private sealed class ResolverAuthorizer : IMessagingAuthorizer
    {
        public bool Allowed { get; set; } = true;
        public int Calls { get; private set; }
        public ValueTask<MessagingAuthorizationDecision> AuthorizeAsync(MessagingActor actor, MessagingPermission permission,
            ConversationId? conversationId = null, MessagingActor? target = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromResult(new MessagingAuthorizationDecision(Allowed));
        }
    }

    [Fact]
    public async Task MessagingRecipientRequiresCurrentDeviceBeforeAndAfterCloudDecision()
    {
        var grant = Grant() with { Scope = "messaging.device", DeviceId = Ulid.NewUlid().ToString() };
        var target = new PrincipalId(Ulid.NewUlid());
        var state = new DeviceState { Active = true };
        var recipientCalls = 0;
        var revokeAfterRecipient = false;
        using var http = Client(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/messaging-recipient", StringComparison.Ordinal))
            {
                recipientCalls++;
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal(target.Value.ToString(), body.RootElement.GetProperty("targetPrincipalId").GetString());
                Assert.Equal(grant.TokenId, body.RootElement.GetProperty("grant").GetProperty("tokenId").GetString());
                if (revokeAfterRecipient)
                    state.Active = false;
            }
            return Json(HttpStatusCode.OK, "{\"authorized\":true}");
        });
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, state);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/messaging/conversations";
        Assert.True(await authority.IsMessagingRecipientAsync(grant, context, target, default));
        Assert.Equal(1, recipientCalls);
        state.Active = false;
        Assert.False(await authority.IsMessagingRecipientAsync(grant, context, target, default));
        Assert.Equal(1, recipientCalls);
        state.RevokeAfterFirstCheck = false;
        state.Active = true;
        revokeAfterRecipient = true;
        Assert.False(await authority.IsMessagingRecipientAsync(grant, context, target, default));
        Assert.Equal(2, recipientCalls);
        state.Active = true;
        state.RevokeAfterFirstCheck = true;
        state.Calls = 0;
        Assert.False(await authority.IsMessagingRecipientAsync(grant, context, target, default));
        Assert.Equal(2, recipientCalls);
        Assert.False(await authority.IsMessagingRecipientAsync(grant with { Scope = "docs.assistant", DeviceId = null }, context, target, default));
        Assert.False(await authority.IsMessagingRecipientAsync(grant, context, default, default));
    }

    [Fact]
    public async Task MobileIssuerUsesVerifiedDeviceAndDoesNotExtendRefreshFamily()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        await using var db = new OpenConnectDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();
        var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var app = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        var record = new DeviceRecord(tenant, app, principal, device, DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now);
        await store.UpsertDeviceAsync(record);
        var exchange = new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", new InMemoryIdentityRevocationStore());
        var accessExpiry = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(4).ToUnixTimeSeconds());
        using var http = Client(request => request.RequestUri!.AbsolutePath.EndsWith("/device-grants", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { token = exchange.IssueToken(cloud, app, principal, "messaging.device", accessExpiry, device.Value.ToString()), expiresAt = accessExpiry }))
            : Json(HttpStatusCode.OK, "{\"authorized\":true}"));
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, new ProductionDeviceStateReader(store));
        var issuer = new ProductionMobileTokenIssuer(new CloudDeviceGrantClient(http, exchange, authority, TimeProvider.System), store,
            Options.Create(new MessagingHostingOptions { Audience = "mobile" }), TimeProvider.System);
        var first = await issuer.IssueAsync(tenant, app, principal, device, "issuer", "subject", "mobile");
        Assert.Equal(43, first.RefreshToken.Length);
        Assert.Equal(43, first.FamilyId.Length);
        var grant = new RefreshGrantRecord(tenant, app, first.RefreshGrantId, first.FamilyId, device, principal,
            "issuer", "subject", "mobile", "hash", RefreshGrantStatus.Active, now, first.RefreshTokenExpiresAt);
        var second = await issuer.RotateAsync(grant);
        Assert.Equal(first.FamilyId, second.FamilyId);
        Assert.Equal(first.RefreshTokenExpiresAt, second.RefreshTokenExpiresAt);
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        await store.UpsertDeviceAsync(record with { Status = DeviceStatus.Revoked, RevokedAt = now });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await issuer.RotateAsync(grant));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await issuer.IssueAsync(tenant, app, principal, device, "issuer", "subject", "wrong-audience"));
    }

    [Fact]
    public async Task DeviceGrantClientChecksSignedScopeIdentityAndCurrentDevice()
    {
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new OpenConnect.Abstractions.Messaging.DeviceId(Ulid.NewUlid());
        var app = Guid.NewGuid().ToString("D");
        var expiry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds());
        var exchange = new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", new InMemoryIdentityRevocationStore());
        var token = exchange.IssueToken(cloud, app, principal, "messaging.device", expiry, device.Value.ToString());
        var state = new DeviceState { Active = true };
        var calls = 0;
        using var http = Client(request =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath.EndsWith("/device-grants", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { token, expiresAt = expiry }));
            Assert.EndsWith("/check", request.RequestUri.AbsolutePath);
            return Json(HttpStatusCode.OK, "{\"authorized\":true}");
        });
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, state);
        var client = new CloudDeviceGrantClient(http, exchange, authority, TimeProvider.System);
        var issued = await client.IssueAsync(tenant, app, principal, device, default);
        Assert.Equal(token, issued.Token);
        Assert.Equal(expiry, issued.Expiry);
        Assert.Equal(2, calls);
        state.Active = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.IssueAsync(tenant, app, principal, device, default));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task DeviceGrantClientRejectsDifferentPrincipalBeforeCloudAdmission()
    {
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new OpenConnect.Abstractions.Messaging.DeviceId(Ulid.NewUlid());
        var app = Guid.NewGuid().ToString("D");
        var expiry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds());
        var exchange = new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", new InMemoryIdentityRevocationStore());
        var wrong = exchange.IssueToken(cloud, app, new PrincipalId(Ulid.NewUlid()), "messaging.device", expiry, device.Value.ToString());
        var calls = 0;
        using var http = Client(_ => { calls++; return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { token = wrong, expiresAt = expiry })); });
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, new DeviceState { Active = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CloudDeviceGrantClient(http, exchange, authority, TimeProvider.System)
            .IssueAsync(tenant, app, principal, device, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task MobileGrantRequiresActiveDeviceBeforeAndAfterCloudDecision()
    {
        var device = Ulid.NewUlid().ToString();
        var grant = Grant() with { Scope = "messaging.device", DeviceId = device };
        var state = new DeviceState { Active = true };
        using var http = Client(_ => Json(HttpStatusCode.OK, "{\"authorized\":true}"));
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System, state);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/openconnect/v1/messaging/conversations";
        Assert.True(await authority.IsAuthorizedAsync(grant, context, default));
        Assert.Equal(2, state.Calls);
        state.Active = false;
        Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        state.Active = true;
        state.RevokeAfterFirstCheck = true;
        state.Calls = 0;
        Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        state.RevokeAfterFirstCheck = false;
        state.Active = true;
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/devices/enrollment";
        Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        context.Request.Path = "/openconnect/v1/messaging/conversations/invalid/messages";
        Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/messaging/realtime/ticket";
        Assert.True(await authority.IsAuthorizedAsync(grant, context, default));
        context.Request.Method = "GET";
        context.Request.Path = "/openconnect/v1/messaging/realtime";
        Assert.True(await authority.IsAuthorizedAsync(grant, context, default));
        foreach (var route in new[] { ("DELETE", "/openconnect/v1/messaging/conversations"),
            ("POST", "/openconnect/v1/messaging/events"), ("GET", "/openconnect/v1/messaging/calls/" + Ulid.NewUlid() + "/accept"),
            ("POST", "/openconnect/v1/tasks"), ("GET", "/openconnect/v1/devices/" + device + "/push"),
            ("GET", "/openconnect/v1/messaging/realtime/ticket"), ("POST", "/openconnect/v1/messaging/realtime") })
        {
            context.Request.Method = route.Item1;
            context.Request.Path = route.Item2;
            Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        }
        Assert.False(await new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System).IsAuthorizedAsync(grant, context, default));
    }

    private sealed class DeviceState : IProductionDeviceStateReader
    {
        public bool Active { get; set; }
        public bool RevokeAfterFirstCheck { get; set; }
        public int Calls { get; set; }
        public ValueTask<bool> IsActiveAsync(ScopedIdentityGrant grant, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(Active && (!RevokeAfterFirstCheck || Calls == 1));
        }
    }

    [Fact]
    public async Task EnrollmentRoutesRequireGrantBoundStepUpCheck()
    {
        var calls = 0;
        using var http = Client(request =>
        {
            calls++;
            Assert.Equal("/cloud/internal/v1/application-grants/step-up-check", request.RequestUri!.AbsolutePath);
            return Json(HttpStatusCode.OK, "{\"authorized\":true}");
        });
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System);
        var grant = Grant();
        var context = new DefaultHttpContext();
        var id = Ulid.NewUlid().ToString();
        foreach (var route in new[] { ("POST", "/openconnect/v1/devices/enrollment"),
            ("POST", $"/openconnect/v1/devices/enrollment/{id}/confirm"), ("DELETE", $"/openconnect/v1/devices/{id}") })
        {
            context.Request.Method = route.Item1;
            context.Request.Path = route.Item2;
            Assert.True(await authority.IsAuthorizedAsync(grant, context, default));
        }
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/devices/token/refresh";
        Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        Assert.Equal(3, calls);
        using var denied = Client(_ => Json(HttpStatusCode.Forbidden, "{}"));
        context.Request.Path = "/openconnect/v1/devices/enrollment";
        Assert.False(await new CloudProductionGrantAuthority(denied, new Sessions(), TimeProvider.System).IsAuthorizedAsync(grant, context, default));
    }

    [Fact]
    public async Task TaskProviderUsesIssuedCredentialOnlyForItsCloudRequest()
    {
        var grant = Grant();
        var task = new HostTaskExecution(new TaskId(Ulid.NewUlid()), grant.HostTenantId, grant.PrincipalId,
            new SessionId(Ulid.NewUlid()), "hello", "key")
        { Authorization = new HostTaskAuthorization(grant.CloudTenantId, grant.ApplicationId, grant.TokenId, null, grant.Scope, grant.ExpiresAtUtc) };
        var secret = "oc_prd_" + Guid.NewGuid().ToString("N") + "_" + new string('a', 43);
        using var authority = Client(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { secret, expiresAt = grant.ExpiresAtUtc })));
        using var gateway = Client(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, "{\"status\":\"ready\",\"capabilities\":[\"inference.chat\"]}");
            Assert.Equal("/cloud/v1/inference/chat", request.RequestUri!.AbsolutePath);
            Assert.Equal(secret, request.Headers.Authorization!.Parameter);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var root = body.RootElement;
            var response = Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                schemaVersion = "openconnect.cloud.inference.result/v1",
                requestId = root.GetProperty("requestId").GetString(),
                modelId = root.GetProperty("modelId").GetString(),
                traceId = "trace",
                output = "answer",
                usage = new { inputTokens = 1, outputTokens = 1 }
            }));
            response.Headers.Add("x-openconnect-finish-reason", "stop");
            return response;
        });
        var provider = new CloudTaskChatProvider(() => new CloudDelegatedCredentialClient(authority, TimeProvider.System),
            () => gateway, new MetaReasoningModelConfig(new Uri("https://api.meta.ai/v1"), "model-1"), TimeProvider.System,
            NullLogger<CloudTaskChatProvider>.Instance);
        Assert.True(await provider.IsReadyAsync(default));
        var chat = await provider.CreateAsync(task, default);
        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);
        Assert.Equal("answer", response.Text);
    }

    [Fact]
    public async Task TaskProviderReadinessRequiresInferenceCapability()
    {
        using var gateway = Client(_ => Json(HttpStatusCode.OK, "{\"status\":\"ready\",\"capabilities\":[]}"));
        var provider = new CloudTaskChatProvider(() => throw new InvalidOperationException(), () => gateway,
            new MetaReasoningModelConfig(new Uri("https://api.meta.ai/v1"), "model-1"), TimeProvider.System,
            NullLogger<CloudTaskChatProvider>.Instance);
        Assert.False(await provider.IsReadyAsync(default));
    }

    [Fact]
    public async Task TaskProviderWaitsForCloudDependencyChecksAndHonorsCancellation()
    {
        using var gateway = new HttpClient(new DelayedReadinessHandler()) { BaseAddress = new Uri("https://gateway.example.test/") };
        var provider = new CloudTaskChatProvider(() => throw new InvalidOperationException(), () => gateway,
            new MetaReasoningModelConfig(new Uri("https://api.meta.ai/v1"), "model-1"), TimeProvider.System,
            NullLogger<CloudTaskChatProvider>.Instance);
        Assert.True(await provider.IsReadyAsync(default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await provider.IsReadyAsync(cancellation.Token));
    }

    private sealed class DelayedReadinessHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(11), cancellationToken);
            return Json(HttpStatusCode.OK, "{\"status\":\"ready\",\"capabilities\":[\"inference.chat\"]}");
        }
    }

    [Fact]
    public async Task DelegatedCredentialIsBoundToTaskAndExactGrant()
    {
        var grant = Grant();
        var task = new HostTaskExecution(new TaskId(Ulid.NewUlid()), grant.HostTenantId, grant.PrincipalId,
            new SessionId(Ulid.NewUlid()), "hello", "key")
        { Authorization = new HostTaskAuthorization(grant.CloudTenantId, grant.ApplicationId, grant.TokenId, null, grant.Scope, grant.ExpiresAtUtc) };
        var secret = "oc_prd_" + Guid.NewGuid().ToString("N") + "_" + new string('a', 43);
        var calls = 0;
        using var http = Client(request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/cloud/internal/v1/application-grants/delegated-credentials", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(task.TaskId.Value.ToString(), body.RootElement.GetProperty("taskId").GetString());
            Assert.Equal(grant.TokenId, body.RootElement.GetProperty("grant").GetProperty("tokenId").GetString());
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { secret, expiresAt = grant.ExpiresAtUtc }));
        });
        var client = new CloudDelegatedCredentialClient(http, TimeProvider.System);
        Assert.Equal(secret, await client.IssueAsync(task, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.IssueAsync(task with { Authorization = task.Authorization! with { Scope = "other" } }, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DelegatedCredentialRejectsAmbiguousOrExtendedResponsesWithoutRetry()
    {
        var grant = Grant();
        var task = new HostTaskExecution(new TaskId(Ulid.NewUlid()), grant.HostTenantId, grant.PrincipalId,
            new SessionId(Ulid.NewUlid()), "hello", "key")
        { Authorization = new HostTaskAuthorization(grant.CloudTenantId, grant.ApplicationId, grant.TokenId, null, grant.Scope, grant.ExpiresAtUtc) };
        var secret = "oc_prd_" + Guid.NewGuid().ToString("N") + "_" + new string('a', 43);
        foreach (var body in new[] {
            JsonSerializer.Serialize(new { secret, expiresAt = grant.ExpiresAtUtc.AddSeconds(1) }),
            JsonSerializer.Serialize(new { secret, expiresAt = grant.ExpiresAtUtc, extra = true }),
            "{\"secret\":\"" + secret + "\",\"secret\":\"" + secret + "\",\"expiresAt\":\"" + grant.ExpiresAtUtc.ToString("O") + "\"}",
            "not-json" })
        {
            var calls = 0;
            using var http = Client(_ => { calls++; return Json(HttpStatusCode.OK, body); });
            await Assert.ThrowsAsync<InvalidOperationException>(() => new CloudDelegatedCredentialClient(http, TimeProvider.System).IssueAsync(task, default));
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task ReadinessRequiresAcknowledgmentFromPrivateAuthority()
    {
        using var good = Client(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/cloud/internal/v1/application-grants/ready", request.RequestUri!.AbsolutePath);
            return Json(HttpStatusCode.OK, """{"ready":true}""");
        });
        Assert.True(await new CloudProductionGrantAuthority(good, new Sessions(), TimeProvider.System).IsReadyAsync(default));
        using var bad = Client(_ => Json(HttpStatusCode.OK, """{"ready":true,"extra":1}"""));
        Assert.False(await new CloudProductionGrantAuthority(bad, new Sessions(), TimeProvider.System).IsReadyAsync(default));
    }

    [Fact]
    public async Task ChecksPrivateCloudAuthorityOnlyForAllowedRoutes()
    {
        var grant = Grant();
        var calls = 0;
        var sessions = new Sessions();
        using var http = Client(request =>
        {
            calls++;
            Assert.Equal("/cloud/internal/v1/application-grants/check", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(grant.CloudTenantId, body.RootElement.GetProperty("tenantId").GetGuid());
            Assert.Equal(grant.PrincipalId.Value.ToString(), body.RootElement.GetProperty("principalId").GetString());
            Assert.Equal(grant.TokenId, body.RootElement.GetProperty("tokenId").GetString());
            return Json(HttpStatusCode.OK, """{"authorized":true}""");
        });
        var authority = new CloudProductionGrantAuthority(http, sessions, TimeProvider.System);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/tasks";
        Assert.True(await authority.IsAuthorizedAsync(grant, context, default));
        foreach (var path in new[] { "/openconnect/v1/messaging/conversations", "/openconnect/v1/tasks/other/delete",
            "/openconnect/v1/tasks//cancel", "/openconnect/v1/tasks%2fother", "/admin" })
        {
            context.Request.Path = path;
            Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        }
        context.Request.Method = "DELETE";
        context.Request.Path = "/openconnect/v1/tasks";
        Assert.False(await authority.IsAuthorizedAsync(grant, context, default));
        context.Request.Method = "POST";
        Assert.False(await authority.IsAuthorizedAsync(grant with { Scope = "voice" }, context, default));
        Assert.False(await authority.IsAuthorizedAsync(grant with { DeviceId = "device" }, context, default));
        Assert.False(await authority.IsAuthorizedAsync(grant with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) }, context, default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(403, "{}")]
    [InlineData(503, "{}")]
    [InlineData(200, "{\"authorized\":false}")]
    [InlineData(200, "{\"authorized\":true,\"extra\":1}")]
    [InlineData(200, "{\"authorized\":true,\"authorized\":true}")]
    [InlineData(200, "not-json")]
    public async Task AuthorityFailureOrAmbiguousResponseDenies(int status, string body)
    {
        using var http = Client(_ => Json((HttpStatusCode)status, body));
        var authority = new CloudProductionGrantAuthority(http, new Sessions(), TimeProvider.System);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/tasks";
        Assert.False(await authority.IsAuthorizedAsync(Grant(), context, default));
    }

    [Fact]
    public async Task BackgroundTaskRequiresMatchingGrantAndDurableSession()
    {
        var grant = Grant();
        var task = new HostTaskExecution(new TaskId(Ulid.NewUlid()), grant.HostTenantId, grant.PrincipalId,
            new SessionId(Ulid.NewUlid()), "hello", "key")
        { Authorization = new HostTaskAuthorization(grant.CloudTenantId, grant.ApplicationId, grant.TokenId, null, grant.Scope, grant.ExpiresAtUtc) };
        var sessions = new Sessions { Current = new SessionRecord(task.SessionId, task.TenantId, task.PrincipalId, 1) };
        var calls = 0;
        using var http = Client(_ => { calls++; return Json(HttpStatusCode.OK, """{"authorized":true}"""); });
        var authority = new CloudProductionGrantAuthority(http, sessions, TimeProvider.System);
        Assert.True(await authority.IsTaskAuthorizedAsync(grant, task, default));
        Assert.False(await authority.IsTaskAuthorizedAsync(grant, task with { Authorization = task.Authorization! with { TokenId = "different" } }, default));
        sessions.Current = new SessionRecord(task.SessionId, task.TenantId, new PrincipalId(Ulid.NewUlid()), 1);
        Assert.False(await authority.IsTaskAuthorizedAsync(grant, task, default));
        Assert.Equal(1, calls);
    }

    private static ScopedIdentityGrant Grant()
    {
        var tenant = Guid.NewGuid();
        return new ScopedIdentityGrant("token", tenant, CloudTenantIdentity.ToHostTenantId(tenant), Guid.NewGuid().ToString("D"),
            new PrincipalId(Ulid.NewUlid()), null, "docs.assistant", DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()));
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(new Handler(handler)) { BaseAddress = new Uri("https://authority.example.test/") };

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(handler(request));
    }

    private sealed class Sessions : ISessionStore
    {
        public SessionRecord? Current { get; set; }
        public Task<SessionRecord?> GetAsync(SessionId sessionId, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default) => Task.FromResult(Current);
        public Task<SessionRecord> UpsertAsync(SessionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
