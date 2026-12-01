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
            TenantId = tenant.Value.ToString(), ApplicationId = app, PrincipalId = principal.Value.ToString(),
            DeviceId = device.Value.ToString(), Platform = "Android", DisplayName = "test device",
            PublicKeyBase64 = "YQ==", KeyFingerprint = "test-fingerprint", Status = nameof(DeviceStatus.Verified),
            CreatedAtUtc = now.UtcDateTime, LastSeenAtUtc = now.UtcDateTime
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
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName)) };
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
