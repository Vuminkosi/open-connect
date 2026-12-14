using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Messaging;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class MessagingCommitPostgresTests
{
    [DeviceRevocationPostgresFact]
    public async Task ConcurrentCallAcceptanceCommitsOneStateAndOneAcceptanceEvent()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var human = new PrincipalId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var participant = new ConversationParticipant(conversation, ParticipantKind.Human, human, null,
            ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", conversation, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [participant]);
        var call = new MessagingCallRecord(tenant, "app", new CallId(Ulid.NewUlid()), conversation,
            ParticipantKind.Human, human, null, [human], CallState.Invited, CallMediaSecurityMode.EndpointE2EE,
            now, now.AddMinutes(1));
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(initial);
            await new EfMessagingCallStore<OpenConnectDbContext>(setup).CreateCallAsync(call);
        }
        var firstGate = new AfterConversationLockGate();
        var secondGate = new CommitGate();
        var firstOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(firstGate).Options;
        var secondOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(secondGate).Options;
        await using var first = new OpenConnectDbContext(firstOptions);
        await using var second = new OpenConnectDbContext(secondOptions);
        var firstCall = call with { State = CallState.Accepted, AcceptedPrincipalId = human, AcceptedDeviceId = new DeviceId(Ulid.NewUlid()) };
        var secondCall = call with { State = CallState.Accepted, AcceptedPrincipalId = human, AcceptedDeviceId = new DeviceId(Ulid.NewUlid()) };
        var firstAttempt = new EfMessagingCallStore<OpenConnectDbContext>(first).TryTransitionCallAsync(firstCall, CallState.Invited).AsTask();
        Task<bool>? secondAttempt = null;
        try
        {
            await firstGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            secondAttempt = new EfMessagingCallStore<OpenConnectDbContext>(second).TryTransitionCallAsync(secondCall, CallState.Invited).AsTask();
            await secondGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally { secondGate.Resume.TrySetResult(); firstGate.Resume.TrySetResult(); }
        Assert.True(await firstAttempt);
        Assert.NotNull(secondAttempt);
        Assert.False(await secondAttempt);
        await using var verify = new OpenConnectDbContext(options);
        var count = await verify.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" FROM openconnect.\"MessagingReplayEvents\" WHERE \"TenantId\" = {0} AND \"Type\" = {1}",
            tenant.Value.ToString(), MessagingEventTypes.CallAccepted).SingleAsync();
        Assert.Equal(1, count);
        var stored = await new EfMessagingCallStore<OpenConnectDbContext>(verify).GetCallAsync(tenant, call.CallId);
        Assert.Equal(firstCall.AcceptedDeviceId, stored!.AcceptedDeviceId);
    }

    [DeviceRevocationPostgresFact]
    public async Task LastHumanRemovalPreventsStaleCallCreation()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var human = new PrincipalId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var participant = new ConversationParticipant(conversation, ParticipantKind.Human, human, null,
            ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", conversation, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [participant]);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(initial);
        }
        var call = new MessagingCallRecord(tenant, "app", new CallId(Ulid.NewUlid()), conversation,
            ParticipantKind.Human, human, null, [human], CallState.Invited, CallMediaSecurityMode.EndpointE2EE,
            now, now.AddMinutes(1));
        var gate = new CommitGate();
        var gated = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var creator = new OpenConnectDbContext(gated);
        var pending = new EfMessagingCallStore<OpenConnectDbContext>(creator).CreateCallAsync(call).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await using var remover = new OpenConnectDbContext(options);
            var updated = initial with
            {
                MembershipVersion = 2,
                Participants = [participant with { Status = ParticipantStatus.Left, LeaveVersion = 2 }]
            };
            await new EfMessagingConversationStore<OpenConnectDbContext>(remover).UpdateConversationAsync(updated, 1);
        }
        finally { gate.Resume.TrySetResult(); }
        var conflict = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal("conflict", conflict.ErrorCode);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Empty(await verify.Set<MessagingCallEntity>().AsNoTracking().Where(item => item.TenantId == tenant.Value.ToString()).ToListAsync());
        Assert.Equal(nameof(ConversationState.Closed), (await verify.MessagingConversations.AsNoTracking()
            .SingleAsync(item => item.TenantId == tenant.Value.ToString())).State);
    }

    [DeviceRevocationPostgresFact]
    public async Task LastHumanRemovalEndsCallCommittedWhileRemovalWaits()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var human = new PrincipalId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var participant = new ConversationParticipant(conversation, ParticipantKind.Human, human, null,
            ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", conversation, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [participant]);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(initial);
        }
        var call = new MessagingCallRecord(tenant, "app", new CallId(Ulid.NewUlid()), conversation,
            ParticipantKind.Human, human, null, [human], CallState.Invited, CallMediaSecurityMode.EndpointE2EE,
            now, now.AddMinutes(1));
        var creatorGate = new AfterConversationLockGate();
        var removerGate = new CommitGate();
        var creatorOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(creatorGate).Options;
        var removerOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(removerGate).Options;
        await using var creator = new OpenConnectDbContext(creatorOptions);
        await using var remover = new OpenConnectDbContext(removerOptions);
        var creating = new EfMessagingCallStore<OpenConnectDbContext>(creator).CreateCallAsync(call).AsTask();
        Task<ConversationRecord>? removing = null;
        try
        {
            await creatorGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            var updated = initial with
            {
                MembershipVersion = 2,
                Participants = [participant with { Status = ParticipantStatus.Left, LeaveVersion = 2 }]
            };
            removing = new EfMessagingConversationStore<OpenConnectDbContext>(remover).UpdateConversationAsync(updated, 1).AsTask();
            await removerGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            removerGate.Resume.TrySetResult();
            creatorGate.Resume.TrySetResult();
        }
        await creating;
        Assert.NotNull(removing);
        Assert.Equal(ConversationState.Closed, (await removing).State);
        await using var verify = new OpenConnectDbContext(options);
        var storedCall = await new EfMessagingCallStore<OpenConnectDbContext>(verify).GetCallAsync(tenant, call.CallId);
        Assert.NotNull(storedCall);
        Assert.Equal(CallState.Ended, storedCall.State);
        Assert.Equal("last_human_removed", storedCall.EndReason);
    }

    [DeviceRevocationPostgresFact]
    public async Task ConcurrentRemovalPreventsStaleReceiptAndReplayEvent()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var sender = new PrincipalId(Ulid.NewUlid());
        var other = new PrincipalId(Ulid.NewUlid());
        var id = new ConversationId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        ConversationParticipant Participant(PrincipalId principal) => new(id, ParticipantKind.Human, principal, null,
            ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", id, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [Participant(sender), Participant(other)]);
        var message = new MessageRecord(tenant, id, new MessageId(Ulid.NewUlid()), 0, ParticipantKind.Human,
            sender, null, device, new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
            "operation", "digest", now);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            var store = new EfMessagingConversationStore<OpenConnectDbContext>(setup);
            await store.CreateConversationAsync(initial);
            await store.CommitMessageAsync(message);
        }
        var gate = new CommitGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var writer = new OpenConnectDbContext(gatedOptions);
        var receipt = new MessageReceiptRecord(tenant, id, message.MessageId, sender, device, MessageReceiptKind.Read, 1, now);
        var pending = new EfMessagingConversationStore<OpenConnectDbContext>(writer).UpsertReceiptAsync(receipt).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await using var remover = new OpenConnectDbContext(options);
            var updated = initial with
            {
                MembershipVersion = 2,
                CryptoEpoch = 2,
                Participants = initial.Participants.Select(item => item.PrincipalId == sender
                    ? item with { Status = ParticipantStatus.Removed, LeaveVersion = 2 } : item).ToArray()
            };
            await new EfMessagingConversationStore<OpenConnectDbContext>(remover).UpdateConversationAsync(updated, 1);
        }
        finally { gate.Resume.TrySetResult(); }
        var conflict = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal("conflict", conflict.ErrorCode);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Empty(await verify.MessagingReceipts.AsNoTracking().Where(item => item.TenantId == tenant.Value.ToString()).ToListAsync());
        var journalCount = await verify.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" FROM openconnect.\"MessagingReplayEvents\" WHERE \"TenantId\" = {0} AND \"Type\" = {1}",
            tenant.Value.ToString(), MessagingEventTypes.MessageRead).SingleAsync();
        Assert.Equal(0, journalCount);
    }

    [DeviceRevocationPostgresFact]
    public async Task ConcurrentMessagesPreserveUniqueOrderedReplayEventsAfterRetry()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var sender = new PrincipalId(Ulid.NewUlid());
        var id = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var participant = new ConversationParticipant(id, ParticipantKind.Human, sender, null,
            ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", id, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [participant]);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(initial);
        }

        MessageRecord Message(string operation) => new(tenant, id, new MessageId(Ulid.NewUlid()), 0,
            ParticipantKind.Human, sender, null, new DeviceId(Ulid.NewUlid()),
            new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="), operation, operation, now);
        var messages = new[] { Message("one"), Message("two") };
        var gate = new ConcurrentCommitGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        async Task CommitWithRetryAsync(MessageRecord message)
        {
            for (var attempt = 0; ; attempt++)
            {
                await using var db = new OpenConnectDbContext(attempt == 0 ? gatedOptions : options);
                try
                {
                    await new EfMessagingConversationStore<OpenConnectDbContext>(db).CommitMessageAsync(message);
                    return;
                }
                catch (MessagingDomainException ex) when (ex.ErrorCode == "conflict" && attempt < 2) { }
            }
        }

        var pending = Task.WhenAll(messages.Select(CommitWithRetryAsync));
        try
        { await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(45)); }
        finally { gate.Resume.TrySetResult(); }
        await pending;
        await using var verify = new OpenConnectDbContext(options);
        var sequences = await verify.Database.SqlQueryRaw<long>(
            "SELECT \"Sequence\" AS \"Value\" FROM openconnect.\"MessagingReplayEvents\" WHERE \"TenantId\" = {0} ORDER BY \"Sequence\"",
            tenant.Value.ToString()).ToArrayAsync();
        Assert.Equal(new long[] { 1, 2 }, sequences);
        Assert.Equal(2, await verify.MessagingMessages.CountAsync(item => item.TenantId == tenant.Value.ToString()));
        Assert.Equal(2, await verify.Set<OutboxEntity>().CountAsync(item => item.TenantScope == tenant.Value.ToString()));
    }

    [DeviceRevocationPostgresFact]
    public async Task ConcurrentRemovalPreventsDuplicateResultFromEscaping()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var sender = new PrincipalId(Ulid.NewUlid());
        var other = new PrincipalId(Ulid.NewUlid());
        var id = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        ConversationParticipant Participant(PrincipalId principal) => new(id, ParticipantKind.Human, principal, null,
            ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", id, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [Participant(sender), Participant(other)]);
        var message = new MessageRecord(tenant, id, new MessageId(Ulid.NewUlid()), 0, ParticipantKind.Human,
            sender, null, new DeviceId(Ulid.NewUlid()), new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
            "operation", "digest", now);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            var store = new EfMessagingConversationStore<OpenConnectDbContext>(setup);
            await store.CreateConversationAsync(initial);
            await store.CommitMessageAsync(message);
        }
        var gate = new CommitGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var writer = new OpenConnectDbContext(gatedOptions);
        var pending = new EfMessagingConversationStore<OpenConnectDbContext>(writer).CommitMessageAsync(message).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using var remover = new OpenConnectDbContext(options);
            var updated = initial with
            {
                MembershipVersion = 2,
                CryptoEpoch = 2,
                Participants = initial.Participants.Select(item => item.PrincipalId == sender
                    ? item with { Status = ParticipantStatus.Removed, LeaveVersion = 2 } : item).ToArray()
            };
            await new EfMessagingConversationStore<OpenConnectDbContext>(remover).UpdateConversationAsync(updated, 1);
        }
        finally { gate.Resume.TrySetResult(); }
        var conflict = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal("conflict", conflict.ErrorCode);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Single(await verify.MessagingMessages.AsNoTracking().Where(item => item.TenantId == tenant.Value.ToString()).ToListAsync());
        Assert.Single(await verify.Set<OutboxEntity>().AsNoTracking().Where(item => item.TenantScope == tenant.Value.ToString()).ToListAsync(),
            item => item.EventId == $"msg-{message.MessageId.Value}");
        var journalCount = await verify.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" FROM openconnect.\"MessagingReplayEvents\" WHERE \"TenantId\" = {0} AND \"EventId\" = {1}",
            tenant.Value.ToString(), $"msg-{message.MessageId.Value}").SingleAsync();
        Assert.Equal(1, journalCount);
    }

    [DeviceRevocationPostgresFact]
    public async Task ConcurrentRemovalPreventsStaleMessageAndOutboxCommit()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var tenant = new TenantId(Ulid.NewUlid());
        var sender = new PrincipalId(Ulid.NewUlid());
        var other = new PrincipalId(Ulid.NewUlid());
        var id = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        ConversationParticipant Participant(PrincipalId principal) => new(id, ParticipantKind.Human, principal, null,
            ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
        var initial = new ConversationRecord(tenant, "app", id, ConversationSecurityProfile.PrivateE2EE,
            ConversationState.Active, 1, 1, 1, now, [Participant(sender), Participant(other)]);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(initial);
        }
        var gate = new CommitGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var writer = new OpenConnectDbContext(gatedOptions);
        var message = new MessageRecord(tenant, id, new MessageId(Ulid.NewUlid()), 0, ParticipantKind.Human,
            sender, null, new DeviceId(Ulid.NewUlid()), new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="),
            "operation", "digest", now);
        var pending = new EfMessagingConversationStore<OpenConnectDbContext>(writer).CommitMessageAsync(message).AsTask();
        try
        {
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using var remover = new OpenConnectDbContext(options);
            var updated = initial with
            {
                MembershipVersion = 2,
                CryptoEpoch = 2,
                Participants = initial.Participants.Select(item => item.PrincipalId == sender
                    ? item with { Status = ParticipantStatus.Removed, LeaveVersion = 2 } : item).ToArray()
            };
            await new EfMessagingConversationStore<OpenConnectDbContext>(remover).UpdateConversationAsync(updated, 1);
        }
        finally { gate.Resume.TrySetResult(); }
        var conflict = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal("conflict", conflict.ErrorCode);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Empty(await verify.MessagingMessages.AsNoTracking().Where(item => item.TenantId == tenant.Value.ToString()).ToListAsync());
        Assert.DoesNotContain(await verify.Set<OutboxEntity>().AsNoTracking().Where(item => item.TenantScope == tenant.Value.ToString()).ToListAsync(),
            item => item.EventId == $"msg-{message.MessageId.Value}");
        var journalCount = await verify.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" FROM openconnect.\"MessagingReplayEvents\" WHERE \"TenantId\" = {0} AND \"EventId\" = {1}",
            tenant.Value.ToString(), $"msg-{message.MessageId.Value}").SingleAsync();
        Assert.Equal(0, journalCount);
    }

    private sealed class AfterConversationLockGate : DbCommandInterceptor
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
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

    private sealed class ConcurrentCommitGate : DbCommandInterceptor
    {
        private int _arrivals;
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task WaitAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                !command.CommandText.Contains("MessagingConversations", StringComparison.Ordinal) ||
                !command.CommandText.Contains("NextEventSequence", StringComparison.Ordinal))
                return;
            if (Interlocked.Increment(ref _arrivals) == 2)
                Arrived.TrySetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await WaitAsync(command, cancellationToken);
            return result;
        }
    }

    private sealed class CommitGate : DbCommandInterceptor
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("MessagingConversations", StringComparison.Ordinal) &&
                command.CommandText.Contains("NextSequence", StringComparison.Ordinal))
            {
                Arrived.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("MessagingConversations", StringComparison.Ordinal) &&
                command.CommandText.Contains("NextSequence", StringComparison.Ordinal))
            {
                Arrived.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }
}
