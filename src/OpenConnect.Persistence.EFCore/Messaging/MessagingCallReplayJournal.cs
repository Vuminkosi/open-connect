using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Messaging;

internal static class MessagingCallReplayJournal
{
    internal static void Append(DbContext context, MessagingConversationEntity conversation, MessagingCallEntity call,
        CallState state, DateTime occurredAtUtc, long version)
    {
        var type = state switch
        {
            CallState.Invited => MessagingEventTypes.CallInvited,
            CallState.Accepted => MessagingEventTypes.CallAccepted,
            CallState.Declined => MessagingEventTypes.CallDeclined,
            CallState.Missed => MessagingEventTypes.CallMissed,
            CallState.Ended or CallState.Cancelled or CallState.Failed => MessagingEventTypes.CallEnded,
            _ => null
        };
        if (type is null)
            return;
        var recipients = MessagingPersistenceHelpers.DeserializePrincipalIds(call.AllowedHumanRecipientsJson)
            .Select(item => item.Value.ToString()).ToHashSet(StringComparer.Ordinal);
        if (call.CallerKind == nameof(ParticipantKind.Human) && call.CallerPrincipalId is not null)
            recipients.Add(call.CallerPrincipalId);
        if (recipients.Count == 0)
            throw new MessagingDomainException("conflict", "Call audience is unavailable.", 409);
        var audience = JsonSerializer.Serialize(recipients.Order(StringComparer.Ordinal));
        var eventId = $"call-{call.CallId}-v{version}";
        var payload = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            eventId,
            type,
            conversationId = call.ConversationId,
            callId = call.CallId,
            state = state.ToString(),
            occurredAt = occurredAtUtc,
            expiresAt = call.ExpiresAtUtc,
            mediaSecurityMode = call.MediaSecurityMode
        });
        MessagingReplayJournal.Append(context, conversation, eventId, type, payload, occurredAtUtc, null, audience);
        context.Add(new OutboxEntity
        {
            Id = Guid.NewGuid(),
            TenantScope = call.TenantId,
            EventId = eventId,
            Subject = MessagingPersistenceHelpers.BuildDurableSubject(call.TenantId, call.ConversationId),
            SanitizedPayload = payload,
            Status = "pending",
            FencingVersion = 0,
            CreatedUtc = occurredAtUtc,
            NextAttemptUtc = occurredAtUtc,
            Attempts = 0
        });
    }
}
