using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionMessagingHistoryStore(OpenConnectDbContext db, IHttpContextAccessor accessor,
    IMessagingConversationStore conversations) : IMessagingEventReplayStore
{
    public async ValueTask<IReadOnlyList<ConversationRecord>> ListConversationsAsync(TenantId tenantId, PrincipalId principalId,
        int limit, CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || principalId != principal)
            return [];
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var ids = await db.MessagingConversations.AsNoTracking().Where(conversation => conversation.TenantId == tenantText &&
            db.MessagingDevices.Any(item => item.TenantId == tenantText && item.ApplicationId == app &&
                item.PrincipalId == principalText && item.DeviceId == deviceText &&
                item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null) &&
            conversation.ApplicationId == app && db.MessagingParticipants.Any(participant => participant.TenantId == tenantText &&
                participant.ApplicationId == app && participant.ConversationId == conversation.ConversationId &&
                participant.Kind == nameof(ParticipantKind.Human) && participant.PrincipalId == principalText &&
                participant.Status == nameof(ParticipantStatus.Active)))
            .OrderByDescending(conversation => conversation.CreatedAtUtc).ThenBy(conversation => conversation.ConversationId)
            .Take(Math.Clamp(limit, 1, 100)).Select(conversation => conversation.ConversationId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ConversationRecord>(ids.Count);
        foreach (var id in ids)
        {
            var conversation = await conversations.GetConversationAsync(tenant, new ConversationId(Ulid.Parse(id)), cancellationToken).ConfigureAwait(false);
            if (conversation is not null && conversation.TenantId == tenant && conversation.ApplicationId == app &&
                conversation.Participants.Any(member => member.Kind == ParticipantKind.Human && member.PrincipalId == principal && member.Status == ParticipantStatus.Active))
                result.Add(conversation);
        }
        var visible = new List<ConversationRecord>(result.Count);
        foreach (var conversation in result)
            if (await IsMembershipActiveAsync(tenantText, app, principalText, conversation.ConversationId.Value.ToString(), cancellationToken).ConfigureAwait(false))
                visible.Add(conversation);
        return await IsDeviceActiveAsync(tenantText, app, principalText, deviceText, cancellationToken).ConfigureAwait(false)
            ? visible : [];
    }

    public async ValueTask<IReadOnlyList<MessageRecord>> ListMessagesAsync(TenantId tenantId, ConversationId conversationId,
        long afterSequence, int limit, CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || conversationId.Value == default || afterSequence < 0)
            return [];
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var conversationText = conversationId.Value.ToString();
        var rows = await db.MessagingMessages.AsNoTracking().Where(message => message.TenantId == tenantText && message.ApplicationId == app &&
            db.MessagingDevices.Any(item => item.TenantId == tenantText && item.ApplicationId == app &&
                item.PrincipalId == principalText && item.DeviceId == deviceText &&
                item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null) &&
            message.ConversationId == conversationText && message.Sequence > afterSequence && db.MessagingParticipants.Any(member =>
                member.TenantId == tenantText && member.ApplicationId == app && member.ConversationId == conversationText &&
                member.Kind == nameof(ParticipantKind.Human) && member.PrincipalId == principalText && member.Status == nameof(ParticipantStatus.Active)))
            .OrderBy(message => message.Sequence).Take(Math.Clamp(limit, 1, 100)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return await IsDeviceActiveAsync(tenantText, app, principalText, deviceText, cancellationToken).ConfigureAwait(false) &&
            await IsMembershipActiveAsync(tenantText, app, principalText, conversationText, cancellationToken).ConfigureAwait(false)
            ? rows.Select(ToRecord).ToArray() : [];
    }

    private Task<bool> IsMembershipActiveAsync(string tenant, string application, string principal, string conversation,
        CancellationToken cancellationToken) => db.MessagingParticipants.AsNoTracking().AnyAsync(item => item.TenantId == tenant &&
            item.ApplicationId == application && item.ConversationId == conversation && item.Kind == nameof(ParticipantKind.Human) &&
            item.PrincipalId == principal && item.Status == nameof(ParticipantStatus.Active), cancellationToken);

    private Task<bool> IsDeviceActiveAsync(string tenant, string application, string principal, string device,
        CancellationToken cancellationToken) => db.MessagingDevices.AsNoTracking().AnyAsync(item => item.TenantId == tenant &&
            item.ApplicationId == application && item.PrincipalId == principal && item.DeviceId == device &&
            item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null, cancellationToken);

    public ValueTask<IReadOnlyList<MessagingEventEnvelope>> ReplayEventsAsync(TenantId tenantId, PrincipalId principalId, DeviceId? deviceId,
        long afterSequence, int limit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new MessagingDomainException("capability_unavailable", "Durable event replay is unavailable.", 503);
    }

    private static MessageRecord ToRecord(MessagingMessageEntity item) => new(
        new TenantId(Ulid.Parse(item.TenantId)), new ConversationId(Ulid.Parse(item.ConversationId)), new MessageId(Ulid.Parse(item.MessageId)),
        item.Sequence, Enum.Parse<ParticipantKind>(item.SenderKind),
        item.SenderPrincipalId is null ? null : new PrincipalId(Ulid.Parse(item.SenderPrincipalId)),
        item.SenderAgentId is null ? null : new AgentId(item.SenderAgentId),
        item.SenderDeviceId is null ? null : new DeviceId(Ulid.Parse(item.SenderDeviceId)),
        new EncryptedMessageEnvelope(item.Protocol, item.CryptoEpoch, item.CiphertextBase64, item.NonceBase64, item.AuthTagBase64,
            item.AssociatedDataBase64, item.SenderKeyId), item.ClientOperationId, item.PayloadDigestSha256,
        new DateTimeOffset(DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc)), item.CorrelationId);
}
