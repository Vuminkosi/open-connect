using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Storage.Minio;

namespace OpenConnect.Docs.AssistantHost.Identity;

// The key and actor are persisted together before any object upload is attempted.
internal sealed class ProductionAttachmentInitializer(OpenConnectDbContext db, IHttpContextAccessor accessor, TimeProvider clock)
{
    internal async Task<AttachmentRecord> InitializeAsync(TenantId tenantId, ConversationId conversationId, long size,
        string digest, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || conversationId.Value == default || size is <= 0 or > 25 * 1024 * 1024 ||
            digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit) ||
            lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromHours(1))
            throw new MessagingDomainException("invalid_request", "Attachment reservation is invalid.", 400);

        var tenantText = tenant.Value.ToString();
        var conversationText = conversationId.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var conversationLocked = await db.MessagingConversations.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.ConversationId == conversationText && item.State == nameof(ConversationState.Active))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, item => item.State), cancellationToken).ConfigureAwait(false);
        var deviceLocked = await db.MessagingDevices.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.PrincipalId == principalText && item.DeviceId == deviceText && item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, item => item.Status), cancellationToken).ConfigureAwait(false);
        var memberLocked = await db.MessagingParticipants.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.ConversationId == conversationText && item.Kind == nameof(ParticipantKind.Human) && item.PrincipalId == principalText &&
            item.Status == nameof(ParticipantStatus.Active))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, item => item.Status), cancellationToken).ConfigureAwait(false);
        if (conversationLocked != 1 || deviceLocked != 1 || memberLocked != 1)
            throw new MessagingDomainException("unauthorized", "Attachment reservation denied.", 403);

        var attachmentId = new AttachmentId(Ulid.NewUlid());
        var now = clock.GetUtcNow();
        var expires = now.Add(lifetime);
        var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenantText, app, attachmentId.Value.ToString());
        var row = new MessagingAttachmentEntity
        {
            TenantId = tenantText,
            ApplicationId = app,
            ConversationId = conversationText,
            AttachmentId = attachmentId.Value.ToString(),
            ObjectKey = key,
            ObjectVersion = "pending",
            EncryptedSizeBytes = size,
            EncryptedDigestSha256 = digest.ToLowerInvariant(),
            State = nameof(AttachmentState.Reserved),
            CreatedAtUtc = now.UtcDateTime,
            ExpiresAtUtc = expires.UtcDateTime,
            ReservationPrincipalId = principalText,
            ReservationDeviceId = deviceText
        };
        db.MessagingAttachments.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new AttachmentRecord(tenant, attachmentId, conversationId, key, row.ObjectVersion, size,
            row.EncryptedDigestSha256, AttachmentState.Reserved, now, expires);
    }
}
