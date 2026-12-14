using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Persistence.EFCore.Messaging;

internal static class MessagingReplayJournal
{
    internal static void Append(DbContext context, MessagingConversationEntity conversation, string eventId, string type,
        string payload, DateTime occurredAtUtc, string? correlationId, string? audienceJson = null)
    {
        var sequence = context.Entry(conversation).Property<long>("NextEventSequence");
        var current = sequence.CurrentValue;
        if (current < 1 || current == long.MaxValue)
            throw new MessagingDomainException("conflict", "Conversation event sequence is unavailable.", 409);
        sequence.CurrentValue = current + 1;
        context.Add(new MessagingReplayEventEntity
        {
            TenantId = conversation.TenantId,
            ApplicationId = conversation.ApplicationId,
            ConversationId = conversation.ConversationId,
            Sequence = current,
            EventId = eventId,
            Type = type,
            PayloadJson = payload,
            AudienceJson = audienceJson,
            OccurredAtUtc = occurredAtUtc,
            CorrelationId = correlationId
        });
    }
}
