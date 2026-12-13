using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionAttachmentReservationStore(OpenConnectDbContext db, IHttpContextAccessor accessor, TimeProvider clock)
    : IMessagingAttachmentReservationStore
{
    public async ValueTask SaveAsync(MessagingAttachmentReservation reservation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (reservation.TenantId != tenant || reservation.ApplicationId != app || reservation.PrincipalId != principal ||
            reservation.DeviceId != device || reservation.AttachmentId.Value == default || reservation.ConversationId.Value == default ||
            reservation.ExpiresAtUtc <= clock.GetUtcNow())
            throw new MessagingDomainException("unauthorized", "Attachment reservation denied.", 403);
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var attachmentText = reservation.AttachmentId.Value.ToString();
        var conversationText = reservation.ConversationId.Value.ToString();
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = await db.MessagingAttachments.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.AttachmentId == attachmentText && item.ConversationId == conversationText && item.State == nameof(AttachmentState.Reserved) &&
            item.ExpiresAtUtc > now && (item.ReservationPrincipalId == null || item.ReservationPrincipalId == principalText && item.ReservationDeviceId == deviceText) &&
            db.MessagingDevices.Any(dev => dev.TenantId == tenantText && dev.ApplicationId == app && dev.DeviceId == deviceText &&
                dev.PrincipalId == principalText && dev.Status == nameof(DeviceStatus.Verified) && dev.RevokedAtUtc == null) &&
            db.MessagingParticipants.Any(member => member.TenantId == tenantText && member.ApplicationId == app && member.ConversationId == conversationText &&
                member.Kind == nameof(ParticipantKind.Human) && member.PrincipalId == principalText && member.Status == nameof(ParticipantStatus.Active)))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.ReservationPrincipalId, principalText)
                .SetProperty(item => item.ReservationDeviceId, deviceText), cancellationToken).ConfigureAwait(false);
        if (changed != 1)
            throw new MessagingDomainException("conflict", "Attachment reservation is unavailable.", 409);
    }

    public async ValueTask<MessagingAttachmentReservation?> GetAsync(TenantId tenantId, AttachmentId attachmentId, CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || attachmentId.Value == default)
            return null;
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var attachmentText = attachmentId.Value.ToString();
        var now = clock.GetUtcNow().UtcDateTime;
        var row = await db.MessagingAttachments.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.AttachmentId == attachmentText && (item.State == nameof(AttachmentState.Reserved) || item.State == nameof(AttachmentState.Committed)) && item.ExpiresAtUtc > now &&
            item.ReservationPrincipalId == principalText && item.ReservationDeviceId == deviceText, cancellationToken).ConfigureAwait(false);
        return row is null ? null : new MessagingAttachmentReservation(tenant, app, attachmentId, new ConversationId(Ulid.Parse(row.ConversationId)),
            principal, device, new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAtUtc, DateTimeKind.Utc)));
    }

    public async ValueTask RemoveAsync(TenantId tenantId, AttachmentId attachmentId, CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || attachmentId.Value == default)
            return;
        var tenantText = tenant.Value.ToString();
        var attachmentText = attachmentId.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        await db.MessagingAttachments.Where(item => item.TenantId == tenantText && item.ApplicationId == app && item.AttachmentId == attachmentText &&
            item.State == nameof(AttachmentState.Reserved) && item.ReservationPrincipalId == principalText && item.ReservationDeviceId == deviceText)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.ReservationPrincipalId, (string?)null)
                .SetProperty(item => item.ReservationDeviceId, (string?)null), cancellationToken).ConfigureAwait(false);
    }
}
