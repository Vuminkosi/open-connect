using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Persistence.EFCore.Messaging;

public sealed class EfMessagingCallStore<TContext>(TContext context)
    : IMessagingCallStore
    where TContext : DbContext
{
    public async ValueTask<MessagingCallRecord> CreateCallAsync(
        MessagingCallRecord call,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        var applicationId = MessagingPersistenceHelpers.RequireApplicationId(call.ApplicationId);
        var tenant = MessagingPersistenceHelpers.Scope(call.TenantId);
        var conv = MessagingPersistenceHelpers.Scope(call.ConversationId);

        if (call.AllowedHumanRecipients.Count == 0)
            throw new MessagingDomainException("invalid_request", "A call must include at least one allowed human recipient.", 400);

        await using var tx = await MessagingPersistenceHelpers.BeginIfNeededAsync(context, cancellationToken).ConfigureAwait(false);
        var conversation = await context.Set<MessagingConversationEntity>()
            .AsNoTracking()
            .Include(c => c.Participants)
            .SingleOrDefaultAsync(
                c => c.TenantId == tenant && c.ApplicationId == applicationId && c.ConversationId == conv,
                cancellationToken)
            .ConfigureAwait(false);

        if (conversation is null)
            throw new MessagingDomainException("not_found", "Conversation not found.", 404);

        if (!string.Equals(conversation.State, nameof(ConversationState.Active), StringComparison.Ordinal))
            throw new MessagingDomainException("conflict", "Cannot start a call in a non-active conversation.", 409);

        var hasActiveHuman = conversation.Participants.Any(p =>
            string.Equals(p.Kind, nameof(ParticipantKind.Human), StringComparison.Ordinal)
            && string.Equals(p.Status, nameof(ParticipantStatus.Active), StringComparison.Ordinal));
        if (!hasActiveHuman)
            throw new MessagingDomainException("conflict", "Cannot start a call without an active human participant.", 409);

        var locked = await context.Set<MessagingConversationEntity>()
            .Where(c => c.TenantId == tenant && c.ApplicationId == applicationId && c.ConversationId == conv &&
                c.State == nameof(ConversationState.Active) && c.MembershipVersion == conversation.MembershipVersion)
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.NextSequence, c => c.NextSequence), cancellationToken)
            .ConfigureAwait(false);
        if (locked != 1)
            throw new MessagingDomainException("conflict", "Conversation membership changed during call creation.", 409);
        var journalConversation = await context.Set<MessagingConversationEntity>()
            .SingleAsync(c => c.TenantId == tenant && c.ApplicationId == applicationId && c.ConversationId == conv, cancellationToken)
            .ConfigureAwait(false);

        var entity = new MessagingCallEntity
        {
            TenantId = tenant,
            ApplicationId = applicationId,
            CallId = MessagingPersistenceHelpers.Scope(call.CallId),
            ConversationId = conv,
            CallerKind = call.CallerKind.ToString(),
            CallerPrincipalId = call.CallerPrincipalId.HasValue ? MessagingPersistenceHelpers.Scope(call.CallerPrincipalId.Value) : null,
            CallerAgentId = call.CallerAgentId.HasValue ? MessagingPersistenceHelpers.Scope(call.CallerAgentId.Value) : null,
            AllowedHumanRecipientsJson = MessagingPersistenceHelpers.SerializePrincipalIds(call.AllowedHumanRecipients),
            State = call.State.ToString(),
            MediaSecurityMode = call.MediaSecurityMode.ToString(),
            CreatedAtUtc = MessagingPersistenceHelpers.Utc(call.CreatedAt),
            ExpiresAtUtc = MessagingPersistenceHelpers.Utc(call.ExpiresAt),
            AcceptedDeviceId = call.AcceptedDeviceId.HasValue ? MessagingPersistenceHelpers.Scope(call.AcceptedDeviceId.Value) : null,
            AcceptedPrincipalId = call.AcceptedPrincipalId.HasValue ? MessagingPersistenceHelpers.Scope(call.AcceptedPrincipalId.Value) : null,
            VoiceSessionId = call.VoiceSessionId.HasValue ? MessagingPersistenceHelpers.Scope(call.VoiceSessionId.Value) : null,
            AdmissionTokenHash = call.AdmissionTokenHash,
            EndedAtUtc = MessagingPersistenceHelpers.Utc(call.EndedAt),
            EndReason = call.EndReason,
            Version = 1
        };

        context.Add(entity);
        MessagingCallReplayJournal.Append(context, journalConversation, entity, call.State, entity.CreatedAtUtc, entity.Version);
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            context.ChangeTracker.Clear();
            throw new MessagingDomainException("conflict", "Call already exists.", 409, ex);
        }

        if (tx is not null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        context.ChangeTracker.Clear();
        return ToRecord(entity);
    }

    public async ValueTask<MessagingCallRecord?> GetCallAsync(
        TenantId tenantId,
        CallId callId,
        CancellationToken cancellationToken = default)
    {
        var tenant = MessagingPersistenceHelpers.Scope(tenantId);
        var id = MessagingPersistenceHelpers.Scope(callId);

        var entity = await context.Set<MessagingCallEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.TenantId == tenant && c.CallId == id, cancellationToken)
            .ConfigureAwait(false);

        return entity is null ? null : ToRecord(entity);
    }

    public async ValueTask<IReadOnlyList<MessagingCallRecord>> GetActiveCallsForConversationAsync(
        TenantId tenantId,
        ConversationId conversationId,
        CancellationToken cancellationToken = default)
    {
        var tenant = MessagingPersistenceHelpers.Scope(tenantId);
        var conv = MessagingPersistenceHelpers.Scope(conversationId);

        var rows = await context.Set<MessagingCallEntity>()
            .AsNoTracking()
            .Where(c => c.TenantId == tenant
                && c.ConversationId == conv
                && MessagingPersistenceHelpers.ActiveCallStates.Contains(c.State))
            .OrderBy(c => c.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(ToRecord).ToArray();
    }

    public async ValueTask<bool> TryTransitionCallAsync(
        MessagingCallRecord updated,
        CallState expectedState,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var tenant = MessagingPersistenceHelpers.Scope(updated.TenantId);
        var id = MessagingPersistenceHelpers.Scope(updated.CallId);
        var expected = expectedState.ToString();
        var nextState = updated.State.ToString();
        var acceptedDeviceId = updated.AcceptedDeviceId.HasValue ? MessagingPersistenceHelpers.Scope(updated.AcceptedDeviceId.Value) : null;
        var acceptedPrincipalId = updated.AcceptedPrincipalId.HasValue ? MessagingPersistenceHelpers.Scope(updated.AcceptedPrincipalId.Value) : null;
        var voiceSessionId = updated.VoiceSessionId.HasValue ? MessagingPersistenceHelpers.Scope(updated.VoiceSessionId.Value) : null;
        var endedAtUtc = MessagingPersistenceHelpers.Utc(updated.EndedAt);

        await using var tx = await MessagingPersistenceHelpers.BeginIfNeededAsync(context, cancellationToken).ConfigureAwait(false);
        var application = MessagingPersistenceHelpers.RequireApplicationId(updated.ApplicationId);
        var conv = MessagingPersistenceHelpers.Scope(updated.ConversationId);
        var current = await context.Set<MessagingCallEntity>()
            .SingleOrDefaultAsync(c => c.TenantId == tenant && c.ApplicationId == application && c.CallId == id &&
                c.ConversationId == conv && c.State == expected, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return false;
        if (current.Version == long.MaxValue)
            throw new MessagingDomainException("conflict", "Call version is unavailable.", 409);
        var conversation = await context.Set<MessagingConversationEntity>()
            .SingleOrDefaultAsync(c => c.TenantId == tenant && c.ApplicationId == application && c.ConversationId == conv,
                cancellationToken).ConfigureAwait(false);
        if (conversation is null)
            return false;
        var locked = await context.Set<MessagingConversationEntity>()
            .Where(c => c.TenantId == tenant && c.ApplicationId == application && c.ConversationId == conv &&
                c.MembershipVersion == conversation.MembershipVersion)
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.NextSequence, c => c.NextSequence), cancellationToken)
            .ConfigureAwait(false);
        if (locked != 1)
            return false;

        // Another transition may have committed while this transaction waited for the lock.
        await context.Entry(current).ReloadAsync(cancellationToken).ConfigureAwait(false);
        await context.Entry(conversation).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (context.Entry(current).State == EntityState.Detached || current.State != expected)
            return false;
        if (context.Entry(conversation).State == EntityState.Detached)
            return false;
        if (current.Version == long.MaxValue)
            throw new MessagingDomainException("conflict", "Call version is unavailable.", 409);

        current.State = nextState;
        current.AcceptedDeviceId = acceptedDeviceId;
        current.AcceptedPrincipalId = acceptedPrincipalId;
        current.VoiceSessionId = voiceSessionId;
        current.AdmissionTokenHash = updated.AdmissionTokenHash;
        current.EndedAtUtc = endedAtUtc;
        current.EndReason = updated.EndReason;
        current.Version++;
        MessagingCallReplayJournal.Append(context, conversation, current, updated.State,
            endedAtUtc ?? DateTime.UtcNow, current.Version);
        try
        { await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false); }
        catch (DbUpdateConcurrencyException) { context.ChangeTracker.Clear(); return false; }
        if (tx is not null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        context.ChangeTracker.Clear();
        return true;
    }

    private static MessagingCallRecord ToRecord(MessagingCallEntity c) =>
        new(
            new TenantId(Ulid.Parse(c.TenantId)),
            c.ApplicationId,
            new CallId(Ulid.Parse(c.CallId)),
            new ConversationId(Ulid.Parse(c.ConversationId)),
            Enum.Parse<ParticipantKind>(c.CallerKind),
            c.CallerPrincipalId is null ? null : new PrincipalId(Ulid.Parse(c.CallerPrincipalId)),
            c.CallerAgentId is null ? null : new AgentId(c.CallerAgentId),
            MessagingPersistenceHelpers.DeserializePrincipalIds(c.AllowedHumanRecipientsJson),
            Enum.Parse<CallState>(c.State),
            Enum.Parse<CallMediaSecurityMode>(c.MediaSecurityMode),
            MessagingPersistenceHelpers.FromUtc(c.CreatedAtUtc),
            MessagingPersistenceHelpers.FromUtc(c.ExpiresAtUtc),
            c.AcceptedDeviceId is null ? null : new DeviceId(Ulid.Parse(c.AcceptedDeviceId)),
            c.AcceptedPrincipalId is null ? null : new PrincipalId(Ulid.Parse(c.AcceptedPrincipalId)),
            c.VoiceSessionId is null ? null : new SessionId(Ulid.Parse(c.VoiceSessionId)),
            c.AdmissionTokenHash,
            MessagingPersistenceHelpers.FromUtc(c.EndedAtUtc),
            c.EndReason);
}
