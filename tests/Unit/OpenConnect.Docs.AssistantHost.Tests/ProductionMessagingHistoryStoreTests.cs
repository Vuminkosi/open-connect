using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionMessagingHistoryStoreTests
{
    [Fact]
    public async Task CompositeReplayChecksDeviceMembershipAndCallAudience()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var caller = new PrincipalId(Ulid.NewUlid());
        var recipient = new PrincipalId(Ulid.NewUlid());
        var outsider = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        db.MessagingDevices.Add(new MessagingDeviceEntity
        {
            TenantId = tenant.Value.ToString(),
            ApplicationId = app,
            PrincipalId = outsider.Value.ToString(),
            DeviceId = device.Value.ToString(),
            Platform = "Android",
            DisplayName = "test device",
            PublicKeyBase64 = "YQ==",
            KeyFingerprint = "test-fingerprint",
            Status = nameof(DeviceStatus.Verified),
            CreatedAtUtc = now.UtcDateTime,
            LastSeenAtUtc = now.UtcDateTime
        });
        await db.SaveChangesAsync();
        var conversationId = new ConversationId(Ulid.NewUlid());
        ConversationParticipant Member(PrincipalId id) => new(conversationId, ParticipantKind.Human, id, null,
            ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        var conversations = new EfMessagingConversationStore<OpenConnectDbContext>(db);
        await conversations.CreateConversationAsync(new ConversationRecord(tenant, app, conversationId,
            ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now,
            [Member(caller), Member(recipient), Member(outsider)]));
        await conversations.CommitMessageAsync(new MessageRecord(tenant, conversationId, new MessageId(Ulid.NewUlid()), 0,
            ParticipantKind.Human, caller, null, device, new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
            "operation", "digest", now));
        await new EfMessagingCallStore<OpenConnectDbContext>(db).CreateCallAsync(new MessagingCallRecord(tenant, app,
            new CallId(Ulid.NewUlid()), conversationId, ParticipantKind.Human, caller, null, [recipient], CallState.Invited,
            CallMediaSecurityMode.EndpointE2EE, now, now.AddMinutes(1)));
        var deliveries = new List<(string App, PrincipalId Principal, MessagingEventEnvelope Envelope)>();
        var router = new ProductionMessagingEventRouter(db, (routedTenant, routedApp, routedPrincipal, routedEvent, _) =>
        {
            Assert.Equal(tenant, routedTenant);
            deliveries.Add((routedApp, routedPrincipal, routedEvent));
            return ValueTask.CompletedTask;
        });
        async Task<string> PayloadAsync(string type)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT PayloadJson FROM MessagingReplayEvents WHERE Type = @type";
            command.Parameters.AddWithValue("@type", type);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        var subject = $"oc.v1.messaging.durable.{tenant.Value}.{conversationId.Value}";
        var messagePayload = await PayloadAsync(MessagingEventTypes.MessageCommitted);
        await router.DispatchAsync(subject, messagePayload, default);
        Assert.Equal(3, deliveries.Count);
        Assert.All(deliveries, item => Assert.Equal(app, item.App));
        deliveries.Clear();
        var callPayload = await PayloadAsync(MessagingEventTypes.CallInvited);
        await router.DispatchAsync(subject, callPayload, default);
        Assert.Equal(new[] { caller.Value.ToString(), recipient.Value.ToString() }.Order(StringComparer.Ordinal),
            deliveries.Select(item => item.Principal.Value.ToString()).Order(StringComparer.Ordinal));
        await Assert.ThrowsAsync<MessagingDomainException>(() => router.DispatchAsync(subject, callPayload.Replace("Invited", "Accepted"), default));
        await Assert.ThrowsAsync<MessagingDomainException>(() => router.DispatchAsync($"oc.v1.messaging.durable.{Ulid.NewUlid()}.{conversationId.Value}", callPayload, default));
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, outsider.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        var replay = new ProductionMessagingCompositeReplayStore(db, new HttpContextAccessor { HttpContext = context });
        var positions = new Dictionary<string, long>();
        var result = await replay.ReplayAsync(tenant, app, outsider, device, positions, 20);
        Assert.Equal(MessagingEventTypes.MessageCommitted, Assert.Single(result).Type);
        await db.Database.ExecuteSqlRawAsync("UPDATE MessagingConversations SET ReplayJournalStartedAtCreation = 0");
        await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await replay.ReplayAsync(tenant, app, outsider, device, positions, 20));
        await Assert.ThrowsAsync<MessagingDomainException>(() => router.DispatchAsync(subject, messagePayload, default));
        await db.Database.ExecuteSqlRawAsync("UPDATE MessagingConversations SET ReplayJournalStartedAtCreation = 1");
        Assert.Empty(await replay.ReplayAsync(tenant, app, outsider, device,
            new Dictionary<string, long> { [conversationId.Value.ToString()] = 1 }, 20));
        await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await replay.ReplayAsync(tenant, Guid.NewGuid().ToString("D"), outsider, device, positions, 20));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.PrincipalId, caller.Value.ToString()));
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, caller.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName));
        var callerEvents = await replay.ReplayAsync(tenant, app, caller, device, positions, 20);
        Assert.Equal(new[] { MessagingEventTypes.MessageCommitted, MessagingEventTypes.CallInvited }, callerEvents.Select(item => item.Type));
        await db.Database.ExecuteSqlRawAsync("UPDATE MessagingReplayEvents SET AudienceJson = NULL WHERE Type = 'messaging.call.invited'");
        await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await replay.ReplayAsync(tenant, app, caller, device, positions, 20));
        await Assert.ThrowsAsync<MessagingDomainException>(() => router.DispatchAsync(subject, callPayload, default));
        var audience = System.Text.Json.JsonSerializer.Serialize(new[] { caller.Value.ToString(), recipient.Value.ToString() });
        await db.Database.ExecuteSqlRawAsync("UPDATE MessagingReplayEvents SET AudienceJson = {0} WHERE Type = 'messaging.call.invited'", audience);
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.PrincipalId, outsider.Value.ToString()));
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, outsider.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName));
        await db.MessagingParticipants.Where(item => item.PrincipalId == outsider.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed)));
        Assert.Empty(await replay.ReplayAsync(tenant, app, outsider, device, positions, 20));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(DeviceStatus.Revoked)));
        await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await replay.ReplayAsync(tenant, app, outsider, device, positions, 20));
    }

    [Fact]
    public async Task HistoryIsScopedToApplicationTenantAndActiveMembership()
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
        db.MessagingDevices.Add(new MessagingDeviceEntity
        {
            TenantId = tenant.Value.ToString(),
            ApplicationId = app,
            PrincipalId = principal.Value.ToString(),
            DeviceId = device.Value.ToString(),
            Platform = "Android",
            DisplayName = "test device",
            PublicKeyBase64 = "YQ==",
            KeyFingerprint = "test-fingerprint",
            Status = nameof(DeviceStatus.Verified),
            CreatedAtUtc = now.UtcDateTime,
            LastSeenAtUtc = now.UtcDateTime
        });
        await db.SaveChangesAsync();
        var store = new EfMessagingConversationStore<OpenConnectDbContext>(db);
        async Task<ConversationId> CreateAsync(TenantId ownerTenant, string application)
        {
            var id = new ConversationId(Ulid.NewUlid());
            var participant = new ConversationParticipant(id, ParticipantKind.Human, principal, null, ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await store.CreateConversationAsync(new ConversationRecord(ownerTenant, application, id, ConversationSecurityProfile.PrivateE2EE,
                ConversationState.Active, 1, 1, 1, now, [participant]));
            await store.CommitMessageAsync(new MessageRecord(ownerTenant, id, new MessageId(Ulid.NewUlid()), 1, ParticipantKind.Human, principal, null, device,
                new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="), "operation", "digest", now));
            return id;
        }
        var visible = await CreateAsync(tenant, app);
        var otherApp = await CreateAsync(tenant, Guid.NewGuid().ToString("D"));
        var otherTenant = await CreateAsync(CloudTenantIdentity.ToHostTenantId(Guid.NewGuid()), app);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        var history = new ProductionMessagingHistoryStore(db, new HttpContextAccessor { HttpContext = context }, store);
        Assert.Equal(visible, Assert.Single(await history.ListConversationsAsync(tenant, principal, 20)).ConversationId);
        Assert.Single(await history.ListMessagesAsync(tenant, visible, 0, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, visible, 1, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, otherApp, 0, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, otherTenant, 0, 20));
        Assert.Empty(await history.ListConversationsAsync(tenant, new PrincipalId(Ulid.NewUlid()), 20));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(DeviceStatus.Revoked)));
        Assert.Empty(await history.ListConversationsAsync(tenant, principal, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, visible, 0, 20));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(DeviceStatus.Verified)));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.RevokedAtUtc, now.UtcDateTime));
        Assert.Empty(await history.ListConversationsAsync(tenant, principal, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, visible, 0, 20));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.RevokedAtUtc, (DateTime?)null)
                .SetProperty(item => item.PrincipalId, new PrincipalId(Ulid.NewUlid()).Value.ToString()));
        Assert.Empty(await history.ListMessagesAsync(tenant, visible, 0, 20));
        await db.MessagingDevices.Where(item => item.DeviceId == device.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.PrincipalId, principal.Value.ToString()));
        await db.MessagingParticipants.Where(item => item.TenantId == tenant.Value.ToString() && item.ConversationId == visible.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed)));
        Assert.Empty(await history.ListConversationsAsync(tenant, principal, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, visible, 0, 20));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await history.ReplayEventsAsync(tenant, principal, device, 0, 20));
    }
}
