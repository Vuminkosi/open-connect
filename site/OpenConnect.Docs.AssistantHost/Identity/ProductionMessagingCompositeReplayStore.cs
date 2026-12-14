using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

// This reader is not registered until every durable event producer and the realtime
// delivery path support the same audience and authorization rules.
internal sealed class ProductionMessagingCompositeReplayStore(OpenConnectDbContext db, IHttpContextAccessor accessor)
    : IMessagingCompositeEventReplayStore
{
    public async ValueTask<IReadOnlyList<MessagingEventEnvelope>> ReplayAsync(TenantId tenantId, string applicationId,
        PrincipalId principalId, DeviceId? deviceId, IReadOnlyDictionary<string, long> positions, int limit,
        CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenant != tenantId || app != applicationId || principal != principalId || deviceId != device ||
            positions.Count > 100 || limit is < 1 or > 100 ||
            positions.Any(item => !IsCanonicalUlid(item.Key) || item.Value < 0))
            throw new MessagingDomainException("unauthorized", "Replay authorization unavailable.", 403);

        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var members = db.MessagingParticipants.AsNoTracking().Where(member => member.TenantId == tenantText &&
            member.ApplicationId == app && member.Kind == nameof(ParticipantKind.Human) &&
            member.PrincipalId == principalText && member.Status == nameof(ParticipantStatus.Active));
        var deviceActive = db.MessagingDevices.AsNoTracking().Where(item => item.TenantId == tenantText &&
            item.ApplicationId == app && item.PrincipalId == principalText && item.DeviceId == deviceText &&
            item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null);
        if (!await deviceActive.AnyAsync(cancellationToken).ConfigureAwait(false))
            throw new MessagingDomainException("unauthorized", "Replay authorization unavailable.", 403);

        if (await db.MessagingConversations.AsNoTracking().AnyAsync(item => item.TenantId == tenantText &&
            item.ApplicationId == app && members.Any(member => member.ConversationId == item.ConversationId) &&
            !EF.Property<bool>(item, "ReplayJournalStartedAtCreation"), cancellationToken).ConfigureAwait(false))
            throw new MessagingDomainException("capability_unavailable", "Replay history is incomplete.", 503);

        var conversations = await members.Select(member => member.ConversationId).Distinct().OrderBy(id => id)
            .Take(101).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (conversations.Length > 100)
            throw new MessagingDomainException("capability_unavailable", "Replay cursor capacity is exhausted.", 503);

        var marker = "\"" + principalText + "\"";
        var pages = new List<List<MessagingReplayEventEntity>>(conversations.Length);
        foreach (var conversation in conversations)
        {
            var after = positions.TryGetValue(conversation, out var value) ? value : 0;
            var rows = await db.Set<MessagingReplayEventEntity>().AsNoTracking().Where(item =>
                item.TenantId == tenantText && item.ApplicationId == app && item.ConversationId == conversation &&
                item.Sequence > after && (item.AudienceJson == null || item.AudienceJson.Contains(marker)) &&
                members.Any(member => member.ConversationId == item.ConversationId) && deviceActive.Any())
                .OrderBy(item => item.Sequence).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
            pages.Add(rows);
        }

        var result = new List<MessagingEventEnvelope>(limit);
        var offsets = new int[pages.Count];
        while (result.Count < limit)
        {
            var next = -1;
            for (var i = 0; i < pages.Count; i++)
            {
                if (offsets[i] == pages[i].Count)
                    continue;
                if (next < 0 || pages[i][offsets[i]].OccurredAtUtc < pages[next][offsets[next]].OccurredAtUtc)
                    next = i;
            }
            if (next < 0)
                break;
            var row = pages[next][offsets[next]++];
            ValidateAudience(row, principalText);
            result.Add(new MessagingEventEnvelope(1, row.EventId, row.Type, tenant,
                new ConversationId(Ulid.Parse(row.ConversationId)), row.Sequence, string.Empty,
                new DateTimeOffset(DateTime.SpecifyKind(row.OccurredAtUtc, DateTimeKind.Utc)), row.PayloadJson, row.CorrelationId));
        }

        if (!await deviceActive.AnyAsync(cancellationToken).ConfigureAwait(false))
            throw new MessagingDomainException("unauthorized", "Replay authorization unavailable.", 403);
        foreach (var conversation in result.Select(item => item.ConversationId!.Value.Value.ToString()).Distinct())
            if (!await members.AnyAsync(member => member.ConversationId == conversation, cancellationToken).ConfigureAwait(false))
                throw new MessagingDomainException("unauthorized", "Replay authorization unavailable.", 403);
        return result;
    }

    private static void ValidateAudience(MessagingReplayEventEntity row, string principal)
    {
        var isCall = row.Type is MessagingEventTypes.CallInvited or MessagingEventTypes.CallAccepted or
            MessagingEventTypes.CallDeclined or MessagingEventTypes.CallEnded or MessagingEventTypes.CallMissed;
        var isShared = row.Type is MessagingEventTypes.MessageCommitted or MessagingEventTypes.MessageDelivered or
            MessagingEventTypes.MessageRead or MessagingEventTypes.MembershipChanged;
        if (isShared && row.AudienceJson is null)
            return;
        if (isCall && row.AudienceJson is not null)
        {
            try
            {
                var audience = JsonSerializer.Deserialize<string[]>(row.AudienceJson);
                if (audience is { Length: > 0 } && audience.All(IsCanonicalUlid) &&
                    audience.Contains(principal, StringComparer.Ordinal))
                    return;
            }
            catch (JsonException) { }
        }
        throw new MessagingDomainException("capability_unavailable", "Replay event authorization unavailable.", 503);
    }

    private static bool IsCanonicalUlid(string? value)
    {
        try
        { return value is not null && Ulid.Parse(value).ToString() == value; }
        catch (Exception error) when (error is FormatException or ArgumentException) { return false; }
    }
}
