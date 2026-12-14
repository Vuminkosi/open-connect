using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Core.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class AtomicMessagingCoordinatorTests
{
    [ApplicationMigrationPostgresFact]
    public async Task CoordinatorRejectsRetryWhenMembershipIsRemovedDuringCommit()
    {
        var adminOptions = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")) { Pooling = false };
        var databaseName = "oc_coordinator_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(adminOptions.ConnectionString);
        await admin.OpenAsync();
        var created = false;
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
                await create.ExecuteNonQueryAsync();
            created = true;
            var databaseOptions = new NpgsqlConnectionStringBuilder(adminOptions.ConnectionString) { Database = databaseName };
            var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(databaseOptions.ConnectionString).Options;
            var tenant = new TenantId(Ulid.NewUlid());
            var first = new PrincipalId(Ulid.NewUlid());
            var second = new PrincipalId(Ulid.NewUlid());
            var conversationId = new ConversationId(Ulid.NewUlid());
            var now = DateTimeOffset.UtcNow;
            ConversationParticipant Participant(PrincipalId principal) => new(conversationId, ParticipantKind.Human, principal, null,
                ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
            var conversation = new ConversationRecord(tenant, "app", conversationId, ConversationSecurityProfile.PrivateE2EE,
                ConversationState.Active, 1, 1, 1, now, [Participant(first), Participant(second)]);
            var actor = new MessagingActor(tenant, "app", ParticipantKind.Human, first);
            var envelope = new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw==");
            await using (var setup = new OpenConnectDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                var store = new EfMessagingConversationStore<OpenConnectDbContext>(setup);
                await store.CreateConversationAsync(conversation);
                await new ConversationCoordinator(store, new Allow(), new Resolver()).CommitMessageAsync(actor, conversationId, envelope, "retry");
            }
            var gate = new RetryGate();
            var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(databaseOptions.ConnectionString).AddInterceptors(gate).Options;
            await using (var writer = new OpenConnectDbContext(gatedOptions))
            {
                var coordinator = new ConversationCoordinator(new EfMessagingConversationStore<OpenConnectDbContext>(writer), new Allow(), new Resolver());
                var pending = coordinator.CommitMessageAsync(actor, conversationId, envelope, "retry").AsTask();
                try
                {
                    await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
                    await using var remover = new OpenConnectDbContext(options);
                    var updated = conversation with
                    {
                        MembershipVersion = 2,
                        CryptoEpoch = 2,
                        Participants = conversation.Participants.Select(item => item.PrincipalId == first
                            ? item with { Status = ParticipantStatus.Removed, LeaveVersion = 2 } : item).ToArray()
                    };
                    await new EfMessagingConversationStore<OpenConnectDbContext>(remover).UpdateConversationAsync(updated, 1);
                }
                finally { gate.Resume.TrySetResult(); }
                var error = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
                Assert.Equal(ErrorCodes.Conflict, error.ErrorCode);
            }
            await using var verify = new OpenConnectDbContext(options);
            Assert.Single(await verify.MessagingMessages.AsNoTracking().ToListAsync());
        }
        finally
        {
            if (created)
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\"", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class RetryGate : DbCommandInterceptor
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("MessagingConversations", StringComparison.Ordinal) &&
                command.CommandText.Contains("NextSequence", StringComparison.Ordinal))
            {
                Arrived.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task CoordinatorUsesSenderScopedAtomicCommitAndPreservesRetriesAcrossEpochChange()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OpenConnectDbContext(new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfMessagingConversationStore<OpenConnectDbContext>(db);
        var coordinator = new ConversationCoordinator(store, new Allow(), new Resolver());
        var tenant = new TenantId(Ulid.NewUlid());
        var first = new PrincipalId(Ulid.NewUlid());
        var second = new PrincipalId(Ulid.NewUlid());
        var conversationId = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        ConversationParticipant Participant(PrincipalId principal) => new(conversationId, ParticipantKind.Human, principal, null,
            ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        var conversation = await store.CreateConversationAsync(new ConversationRecord(tenant, "app", conversationId,
            ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [Participant(first), Participant(second)]));
        var firstActor = new MessagingActor(tenant, "app", ParticipantKind.Human, first);
        var secondActor = new MessagingActor(tenant, "app", ParticipantKind.Human, second);
        var envelope = new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw==");
        var firstResult = await coordinator.CommitMessageAsync(firstActor, conversationId, envelope, "shared-operation");
        var secondResult = await coordinator.CommitMessageAsync(secondActor, conversationId, envelope, "shared-operation");
        Assert.False(firstResult.WasDeduplicated);
        Assert.False(secondResult.WasDeduplicated);
        Assert.NotEqual(firstResult.Message.MessageId, secondResult.Message.MessageId);
        var retry = await coordinator.CommitMessageAsync(firstActor, conversationId, envelope, "shared-operation");
        Assert.True(retry.WasDeduplicated);
        Assert.Equal(firstResult.Message.MessageId, retry.Message.MessageId);
        await store.UpdateConversationAsync(conversation with { MembershipVersion = 2, CryptoEpoch = 2 }, 1);
        var oldEpochRetry = await coordinator.CommitMessageAsync(firstActor, conversationId, envelope, "shared-operation");
        Assert.True(oldEpochRetry.WasDeduplicated);
        Assert.Equal(firstResult.Message.MessageId, oldEpochRetry.Message.MessageId);
        Assert.Equal(2, await db.MessagingMessages.AsNoTracking().CountAsync());
        var current = await store.GetConversationAsync(tenant, conversationId);
        Assert.NotNull(current);
        await store.UpdateConversationAsync(current! with
        {
            MembershipVersion = 3,
            CryptoEpoch = 3,
            Participants = current!.Participants.Select(item => item.PrincipalId == first
                ? item with { Status = ParticipantStatus.Removed, LeaveVersion = 3 } : item).ToArray()
        }, 2);
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await coordinator.CommitMessageAsync(firstActor, conversationId, envelope, "shared-operation"));
    }

    private sealed class Allow : IMessagingAuthorizer
    {
        public ValueTask<MessagingAuthorizationDecision> AuthorizeAsync(MessagingActor actor, MessagingPermission permission,
            ConversationId? conversationId = null, MessagingActor? target = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingAuthorizationDecision(true));
    }

    private sealed class Resolver : IMessagingRecipientResolver
    {
        public ValueTask<MessagingActor?> ResolveHumanAsync(TenantId tenantId, string applicationId, PrincipalId principalId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<MessagingActor?>(new MessagingActor(tenantId, applicationId, ParticipantKind.Human, principalId));
        public ValueTask<MessagingActor?> ResolveAgentAsync(TenantId tenantId, string applicationId, AgentId agentId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<MessagingActor?>(new MessagingActor(tenantId, applicationId, ParticipantKind.Agent, AgentId: agentId));
    }
}
