using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class MessagingHistoryPostgresFactAttribute : FactAttribute
{
    public MessagingHistoryPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_HISTORY_POSTGRES")))
            Skip = "Set OPENCONNECT_TEST_HISTORY_POSTGRES to a disposable PostgreSQL database.";
    }
}

public sealed class ProductionMessagingHistoryPostgresTests
{
    [MessagingHistoryPostgresFact]
    public async Task DeviceRevokedDuringHistoryReadDoesNotReceiveMessages()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_HISTORY_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            setup.MessagingDevices.Add(new MessagingDeviceEntity
            {
                TenantId = tenant.Value.ToString(), ApplicationId = app, PrincipalId = principal.Value.ToString(),
                DeviceId = device.Value.ToString(), Platform = "Android", DisplayName = "test device",
                PublicKeyBase64 = "YQ==", KeyFingerprint = "test-fingerprint", Status = nameof(DeviceStatus.Verified),
                CreatedAtUtc = now.UtcDateTime, LastSeenAtUtc = now.UtcDateTime
            });
            await setup.SaveChangesAsync();
            var store = new EfMessagingConversationStore<OpenConnectDbContext>(setup);
            var participant = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null,
                ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await store.CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [participant]));
            await store.CommitMessageAsync(new MessageRecord(tenant, conversation, new MessageId(Ulid.NewUlid()), 0,
                ParticipantKind.Human, principal, null, device, new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
                "operation", "digest", now));
        }
        var gate = new ReadGate();
        var gated = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var reader = new OpenConnectDbContext(gated);
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName)) };
        await using (var baseline = new OpenConnectDbContext(options))
        {
            var baselineHistory = new ProductionMessagingHistoryStore(baseline, new HttpContextAccessor { HttpContext = context },
                new EfMessagingConversationStore<OpenConnectDbContext>(baseline));
            Assert.Single(await baselineHistory.ListMessagesAsync(tenant, conversation, 0, 20));
        }
        var history = new ProductionMessagingHistoryStore(reader, new HttpContextAccessor { HttpContext = context },
            new EfMessagingConversationStore<OpenConnectDbContext>(reader));
        var pending = history.ListMessagesAsync(tenant, conversation, 0, 20).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await using var revoker = new OpenConnectDbContext(options);
            Assert.Equal(1, await revoker.MessagingDevices.Where(item => item.TenantId == tenant.Value.ToString() &&
                item.ApplicationId == app && item.DeviceId == device.Value.ToString())
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(DeviceStatus.Revoked))));
        }
        finally { gate.Resume.TrySetResult(); }
        Assert.Empty(await pending);
    }

    private sealed class ReadGate : DbCommandInterceptor
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("MessagingMessages", StringComparison.Ordinal) &&
                command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                Arrived.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            }
            return result;
        }
    }
}
