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
    public async Task MembershipRemovedDuringReplayDoesNotReceiveEvents()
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
            await setup.SaveChangesAsync();
            var store = new EfMessagingConversationStore<OpenConnectDbContext>(setup);
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null,
                ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await store.CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
            await store.CommitMessageAsync(new MessageRecord(tenant, conversation, new MessageId(Ulid.NewUlid()), 0,
                ParticipantKind.Human, principal, null, device, new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
                "operation", "digest", now));
        }
        var gate = new ReadGate("MessagingReplayEvents");
        var historyGate = new ReadGate("MessagingMessages");
        var conversationGate = new ReadGate("MessagingConversations", "LEFT JOIN");
        var gated = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        var historyOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(historyGate).Options;
        var conversationOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(conversationGate).Options;
        await using var reader = new OpenConnectDbContext(gated);
        await using var historyReader = new OpenConnectDbContext(historyOptions);
        await using var conversationReader = new OpenConnectDbContext(conversationOptions);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        var replay = new ProductionMessagingCompositeReplayStore(reader, new HttpContextAccessor { HttpContext = context });
        var pending = replay.ReplayAsync(tenant, app, principal, device, new Dictionary<string, long>(), 20).AsTask();
        var history = new ProductionMessagingHistoryStore(historyReader, new HttpContextAccessor { HttpContext = context },
            new EfMessagingConversationStore<OpenConnectDbContext>(historyReader));
        var pendingHistory = history.ListMessagesAsync(tenant, conversation, 0, 20).AsTask();
        var conversationHistory = new ProductionMessagingHistoryStore(conversationReader, new HttpContextAccessor { HttpContext = context },
            new EfMessagingConversationStore<OpenConnectDbContext>(conversationReader));
        var pendingConversations = conversationHistory.ListConversationsAsync(tenant, principal, 20).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await historyGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await conversationGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await using var remover = new OpenConnectDbContext(options);
            Assert.Equal(1, await remover.MessagingParticipants.Where(item => item.TenantId == tenant.Value.ToString() &&
                item.ApplicationId == app && item.ConversationId == conversation.Value.ToString() && item.PrincipalId == principal.Value.ToString())
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(ParticipantStatus.Removed))));
        }
        finally { gate.Resume.TrySetResult(); historyGate.Resume.TrySetResult(); conversationGate.Resume.TrySetResult(); }
        await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Empty(await pendingHistory);
        Assert.Empty(await pendingConversations);
    }

    [MessagingHistoryPostgresFact]
    public async Task DeviceRevokedDuringHistoryReadDoesNotReceiveMessages()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_HISTORY_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var other = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            setup.MessagingDevices.Add(new MessagingDeviceEntity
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
            await setup.SaveChangesAsync();
            var store = new EfMessagingConversationStore<OpenConnectDbContext>(setup);
            var participant = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null,
                ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            var otherParticipant = new ConversationParticipant(conversation, ParticipantKind.Human, other, null,
                ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
            await store.CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [participant, otherParticipant]));
            await store.CommitMessageAsync(new MessageRecord(tenant, conversation, new MessageId(Ulid.NewUlid()), 0,
                ParticipantKind.Human, principal, null, device, new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
                "operation", "digest", now));
            await new EfMessagingCallStore<OpenConnectDbContext>(setup).CreateCallAsync(new MessagingCallRecord(tenant, app,
                new CallId(Ulid.NewUlid()), conversation, ParticipantKind.Human, other, null, [other], CallState.Invited,
                CallMediaSecurityMode.EndpointE2EE, now, now.AddMinutes(1)));
        }
        var gate = new ReadGate("MessagingMessages");
        var replayGate = new ReadGate("MessagingReplayEvents");
        var gated = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        var replayOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(replayGate).Options;
        await using var reader = new OpenConnectDbContext(gated);
        await using var replayReader = new OpenConnectDbContext(replayOptions);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        await using (var baseline = new OpenConnectDbContext(options))
        {
            var baselineHistory = new ProductionMessagingHistoryStore(baseline, new HttpContextAccessor { HttpContext = context },
                new EfMessagingConversationStore<OpenConnectDbContext>(baseline));
            Assert.Single(await baselineHistory.ListMessagesAsync(tenant, conversation, 0, 20));
            var baselineReplay = new ProductionMessagingCompositeReplayStore(baseline, new HttpContextAccessor { HttpContext = context });
            var events = await baselineReplay.ReplayAsync(tenant, app, principal, device, new Dictionary<string, long>(), 20);
            Assert.Equal(MessagingEventTypes.MessageCommitted, Assert.Single(events).Type);
            var delivered = new List<PrincipalId>();
            var router = new ProductionMessagingEventRouter(baseline, (_, routedApp, target, _, _) =>
            {
                Assert.Equal(app, routedApp);
                delivered.Add(target);
                return ValueTask.CompletedTask;
            });
            var callPayload = await baseline.Database.SqlQueryRaw<string>(
                "SELECT \"PayloadJson\" AS \"Value\" FROM openconnect.\"MessagingReplayEvents\" WHERE \"TenantId\" = {0} AND \"Type\" = {1}",
                tenant.Value.ToString(), MessagingEventTypes.CallInvited).SingleAsync();
            await router.DispatchAsync($"oc.v1.messaging.durable.{tenant.Value}.{conversation.Value}", callPayload, default);
            Assert.Equal(other, Assert.Single(delivered));
        }
        var history = new ProductionMessagingHistoryStore(reader, new HttpContextAccessor { HttpContext = context },
            new EfMessagingConversationStore<OpenConnectDbContext>(reader));
        var pending = history.ListMessagesAsync(tenant, conversation, 0, 20).AsTask();
        var replay = new ProductionMessagingCompositeReplayStore(replayReader, new HttpContextAccessor { HttpContext = context });
        var pendingReplay = replay.ReplayAsync(tenant, app, principal, device, new Dictionary<string, long>(), 20).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await replayGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await using var revoker = new OpenConnectDbContext(options);
            Assert.Equal(1, await revoker.MessagingDevices.Where(item => item.TenantId == tenant.Value.ToString() &&
                item.ApplicationId == app && item.DeviceId == device.Value.ToString())
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(DeviceStatus.Revoked))));
        }
        finally { gate.Resume.TrySetResult(); replayGate.Resume.TrySetResult(); }
        Assert.Empty(await pending);
        await Assert.ThrowsAsync<MessagingDomainException>(() => pendingReplay);
    }

    private sealed class ReadGate(string table, string? additional = null) : DbCommandInterceptor
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(table, StringComparison.Ordinal) &&
                (additional is null || command.CommandText.Contains(additional, StringComparison.OrdinalIgnoreCase)) &&
                command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                Arrived.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            }
            return result;
        }
    }
}
