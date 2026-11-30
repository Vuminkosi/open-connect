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
        await db.MessagingParticipants.Where(item => item.TenantId == tenant.Value.ToString() && item.ConversationId == visible.Value.ToString())
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed)));
        Assert.Empty(await history.ListConversationsAsync(tenant, principal, 20));
        Assert.Empty(await history.ListMessagesAsync(tenant, visible, 0, 20));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await history.ReplayEventsAsync(tenant, principal, device, 0, 20));
    }
}
