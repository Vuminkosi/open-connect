using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

// The broker message is a notification, never an authority for its recipients or payload.
internal sealed class ProductionMessagingEventRouter(OpenConnectDbContext db,
    Func<TenantId, string, PrincipalId, MessagingEventEnvelope, CancellationToken, ValueTask> deliver)
{
    internal async Task DispatchAsync(string subject, string payload, CancellationToken cancellationToken)
    {
        var parts = subject.Split('.');
        if (parts.Length != 6 || parts[0] != "oc" || parts[1] != "v1" || parts[2] != "messaging" ||
            parts[3] != "durable" || !IsCanonicalId(parts[4]) || !IsCanonicalId(parts[5]) ||
            string.IsNullOrEmpty(payload) || Encoding.UTF8.GetByteCount(payload) > 65536)
            throw Unavailable();
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count(item => item.NameEquals("eventId")) != 1 ||
            !root.TryGetProperty("eventId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 128 } eventId)
            throw Unavailable();
        var rows = await db.Set<MessagingReplayEventEntity>().AsNoTracking().Where(item => item.TenantId == parts[4] &&
            item.ConversationId == parts[5] && item.EventId == eventId).Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
        // A subject does not encode the application. Ambiguous records must not be routed.
        if (rows.Count != 1 || !string.Equals(rows[0].PayloadJson, payload, StringComparison.Ordinal))
            throw Unavailable();
        var row = rows[0];
        if (!await db.MessagingConversations.AsNoTracking().AnyAsync(item => item.TenantId == row.TenantId &&
            item.ApplicationId == row.ApplicationId && item.ConversationId == row.ConversationId &&
            EF.Property<bool>(item, "ReplayJournalStartedAtCreation"), cancellationToken).ConfigureAwait(false))
            throw Unavailable();
        var isCall = row.Type is MessagingEventTypes.CallInvited or MessagingEventTypes.CallAccepted or
            MessagingEventTypes.CallDeclined or MessagingEventTypes.CallMissed or MessagingEventTypes.CallEnded;
        var isShared = row.Type is MessagingEventTypes.MessageCommitted or MessagingEventTypes.MessageDelivered or
            MessagingEventTypes.MessageRead or MessagingEventTypes.MembershipChanged;
        HashSet<string>? audience = null;
        if (isCall && row.AudienceJson is not null)
        {
            var recipients = JsonSerializer.Deserialize<string[]>(row.AudienceJson);
            if (recipients is not { Length: > 0 and <= 1000 } || recipients.Any(item => !IsCanonicalId(item)))
                throw Unavailable();
            audience = recipients.ToHashSet(StringComparer.Ordinal);
            if (audience.Count != recipients.Length)
                throw Unavailable();
        }
        else if (!isShared || row.AudienceJson is not null)
            throw Unavailable();

        var members = await db.MessagingParticipants.AsNoTracking().Where(member => member.TenantId == row.TenantId &&
            member.ApplicationId == row.ApplicationId && member.ConversationId == row.ConversationId &&
            member.Kind == nameof(ParticipantKind.Human) && member.Status == nameof(ParticipantStatus.Active) && member.PrincipalId != null)
            .Select(member => member.PrincipalId!).Distinct().Take(1001).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (members.Length > 1000 || members.Any(item => !IsCanonicalId(item)))
            throw Unavailable();
        var tenant = new TenantId(Ulid.Parse(row.TenantId));
        var envelope = new MessagingEventEnvelope(1, row.EventId, row.Type, tenant, new ConversationId(Ulid.Parse(row.ConversationId)),
            row.Sequence, string.Empty, new DateTimeOffset(DateTime.SpecifyKind(row.OccurredAtUtc, DateTimeKind.Utc)), row.PayloadJson, row.CorrelationId);
        foreach (var member in members)
            if (audience is null || audience.Contains(member))
                await deliver(tenant, row.ApplicationId, new PrincipalId(Ulid.Parse(member)), envelope, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsCanonicalId(string? text)
    {
        try
        { return text is not null && Ulid.Parse(text).ToString() == text && text != "00000000000000000000000000"; }
        catch (Exception exception) when (exception is FormatException or ArgumentException) { return false; }
    }

    private static MessagingDomainException Unavailable() => new("capability_unavailable", "Realtime event delivery is unavailable.", 503);
}
