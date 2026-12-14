using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionMessagingAuthorizerTests
{
    [Fact]
    public async Task VerifiedTicketIdentitySupportsProductionEventAuthorization()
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
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var expiry = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(5).ToUnixTimeSeconds());
        db.MessagingDevices.Add(new MessagingDeviceEntity
        {
            TenantId = tenant.Value.ToString(),
            ApplicationId = app,
            PrincipalId = principal.Value.ToString(),
            DeviceId = device.Value.ToString(),
            Platform = "Android",
            DisplayName = "test",
            PublicKeyBase64 = "YQ==",
            KeyFingerprint = "fingerprint",
            Status = nameof(DeviceStatus.Verified),
            CreatedAtUtc = now.UtcDateTime,
            LastSeenAtUtc = now.UtcDateTime
        });
        await db.SaveChangesAsync();
        var store = new EfMessagingConversationStore<OpenConnectDbContext>(db);
        var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null,
            ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
        await store.CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
            ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/openconnect/v1/messaging/realtime";
        var revocations = new Revocations();
        var authorizer = new ProductionMessagingAuthorizer(new HttpContextAccessor { HttpContext = context }, new Authority(), revocations,
            new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", revocations), store, TimeProvider.System);
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(options =>
        {
            options.Enabled = true;
            options.UseAuthenticatedApplicationId = true;
            options.RequireRealtimeCredentialValidation = true;
        });
        services.AddSingleton<IMessagingAuthorizer>(authorizer);
        services.AddSingleton<IDeviceEnrollmentStore>(new EfDeviceEnrollmentStore<OpenConnectDbContext>(db));
        services.AddSingleton<IMessagingRealtimeCredentialValidator>(new AllowRealtime());
        using var provider = services.BuildServiceProvider();
        context.RequestServices = provider;
        var actor = new MessagingActor(tenant, app, ParticipantKind.Human, principal, null, device);
        var envelope = new MessagingEventEnvelope(1, "event", MessagingEventTypes.MessageCommitted, tenant, conversation, 1, "", now, "{}");
        var feature = new EventAuthorizationFeature(context, actor, envelope);
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(feature);
        var identity = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device"),
            new Claim("token_id", "token"), new Claim("exp", expiry.ToUnixTimeSeconds().ToString())], ProductionAuthenticationHandler.SchemeName));
        var tickets = (IMessagingAuthenticatedWebSocketTicketService)provider.GetRequiredService<IMessagingWebSocketTicketService>();
        var ticket = await tickets.IssueAuthenticatedAsync(tenant, app, principal, device, null, expiry, identity);
        context.Request.QueryString = new QueryString("?ticket=" + ticket.Ticket);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MessagingRealtimeWebSocketHandler.HandleAsync(context, default));
        Assert.True(feature.Reached);
        Assert.True(feature.Authorized);
        await db.MessagingParticipants.Where(item => item.PrincipalId == principal.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed)));
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        var deniedFeature = new EventAuthorizationFeature(context, actor, envelope);
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(deniedFeature);
        var secondTicket = await tickets.IssueAuthenticatedAsync(tenant, app, principal, device, null, expiry, identity);
        context.Request.QueryString = new QueryString("?ticket=" + secondTicket.Ticket);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MessagingRealtimeWebSocketHandler.HandleAsync(context, default));
        Assert.True(deniedFeature.Reached);
        Assert.False(deniedFeature.Authorized);
    }

    private sealed class AllowRealtime : IMessagingRealtimeCredentialValidator
    {
        public ValueTask<bool> IsAuthorizedAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class EventAuthorizationFeature(HttpContext context, MessagingActor actor, MessagingEventEnvelope envelope)
        : Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature
    {
        internal bool Authorized { get; private set; }
        internal bool Reached { get; private set; }
        public bool IsWebSocketRequest => true;
        public async Task<System.Net.WebSockets.WebSocket> AcceptAsync(WebSocketAcceptContext acceptContext)
        {
            Reached = true;
            Authorized = await MessagingRealtimeEventAuthorization.IsAllowedAsync(
                context.RequestServices.GetRequiredService<IServiceScopeFactory>(), actor, envelope, default);
            throw new InvalidOperationException("Test completed the event authorization check.");
        }
    }

    [Fact]
    public async Task RequiresCurrentDeviceGrantAndActiveScopedConversationMembership()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfMessagingConversationStore<OpenConnectDbContext>(db);
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var id = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var participant = new ConversationParticipant(id, ParticipantKind.Human, principal, null, ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        var peer = new PrincipalId(Ulid.NewUlid());
        var peerParticipant = new ConversationParticipant(id, ParticipantKind.Human, peer, null, ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        await store.CreateConversationAsync(new ConversationRecord(tenant, app, id, ConversationSecurityProfile.Governed,
            ConversationState.Active, 1, 1, 1, now, [participant, peerParticipant]));
        var actor = new MessagingActor(tenant, app, ParticipantKind.Human, principal, DeviceId: device);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = $"/openconnect/v1/messaging/conversations/{id.Value}";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device"),
            new Claim("token_id", "token"), new Claim("exp", now.AddMinutes(5).ToUnixTimeSeconds().ToString())
        ], ProductionAuthenticationHandler.SchemeName));
        var authority = new Authority();
        var revocations = new Revocations();
        var exchange = new ProductionIdentityExchange("test-signing-key-with-at-least-32-bytes", revocations);
        var authorizer = new ProductionMessagingAuthorizer(new HttpContextAccessor { HttpContext = context }, authority, revocations, exchange, store, TimeProvider.System);
        Assert.True((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id)).Allowed);
        var peerActor = actor with { PrincipalId = peer, DeviceId = null };
        Assert.True((await authorizer.AuthorizeAsync(actor, MessagingPermission.Send, id, peerActor)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Send, id, peerActor with { PrincipalId = new PrincipalId(Ulid.NewUlid()) })).Allowed);
        Assert.True((await authorizer.AuthorizeAsync(actor, MessagingPermission.Send, target: actor)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Send, target: peerActor)).Allowed);
        await db.MessagingParticipants.Where(item => item.PrincipalId == peer.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed)));
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Send, id, peerActor)).Allowed);
        await db.MessagingParticipants.Where(item => item.PrincipalId == peer.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Active)));
        var identity = (ClaimsIdentity)context.User.Identity!;
        identity.AddClaim(new Claim("application_id", app));
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id)).Allowed);
        identity.RemoveClaim(identity.FindAll("application_id").Last());
        Assert.False((await authorizer.AuthorizeAsync(actor with { Kind = ParticipantKind.Agent, PrincipalId = null, AgentId = new AgentId("agent") }, MessagingPermission.Receive, id)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id,
            actor with { TenantId = CloudTenantIdentity.ToHostTenantId(Guid.NewGuid()) })).Allowed);
        authority.Throw = true;
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id)).Allowed);
        authority.Throw = false;
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id, cancellationToken: canceled.Token));
        }
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Invite, id)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Approval, id)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor with { ApplicationId = Guid.NewGuid().ToString("D") }, MessagingPermission.Receive, id)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor with { DeviceId = new DeviceId(Ulid.NewUlid()) }, MessagingPermission.Receive, id)).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, new ConversationId(Ulid.NewUlid()))).Allowed);
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive)).Allowed);
        authority.DenyAfterFirst = true;
        authority.Calls = 0;
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id)).Allowed);
        authority.DenyAfterFirst = false;
        authority.Calls = 0;
        authority.OnSecondCheck = async () =>
        {
            await db.MessagingParticipants.ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed)));
            await db.MessagingConversations.ExecuteUpdateAsync(update => update.SetProperty(item => item.MembershipVersion, item => item.MembershipVersion + 1));
        };
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id)).Allowed);
        authority.OnSecondCheck = null;
        revocations.Revoked = true;
        Assert.False((await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, id)).Allowed);
    }

    private sealed class Revocations : ISharedIdentityRevocationStore
    {
        internal bool Revoked { get; set; }
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => Revoked;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) => Revoked = true;
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) => Revoked = true;
    }

    private sealed class Authority : IProductionGrantAuthority
    {
        internal bool DenyAfterFirst { get; set; }
        internal int Calls { get; set; }
        internal bool Throw { get; set; }
        internal Func<Task>? OnSecondCheck { get; set; }
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
        public async ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken)
        {
            if (Throw)
                throw new InvalidOperationException("authority unavailable");
            Calls++;
            if (Calls == 2 && OnSecondCheck is not null)
                await OnSecondCheck();
            return Calls == 1 || !DenyAfterFirst;
        }
        public ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
