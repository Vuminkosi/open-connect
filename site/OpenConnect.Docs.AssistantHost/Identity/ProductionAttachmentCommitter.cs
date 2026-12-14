using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Storage.Minio;

namespace OpenConnect.Docs.AssistantHost.Identity;

// Serializes attempts for the persisted object key. A committed object is recovered
// before any retry writes, including when a prior database commit was interrupted.
internal sealed class ProductionAttachmentCommitter(OpenConnectDbContext db, IHttpContextAccessor accessor,
    MinioEncryptedAttachmentStore storage, ConditionalAttachmentWriter writer, TimeProvider clock)
{
    internal async Task<AttachmentRecord> CommitAsync(TenantId tenantId, AttachmentId attachmentId,
        ReadOnlyMemory<byte> ciphertext, CancellationToken cancellationToken)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || attachmentId.Value == default || ciphertext.IsEmpty || ciphertext.Length > 25 * 1024 * 1024)
            throw new MessagingDomainException("invalid_request", "Attachment completion is invalid.", 400);
        var tenantText = tenant.Value.ToString();
        var attachmentText = attachmentId.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var candidate = await db.MessagingAttachments.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == tenantText &&
            item.ApplicationId == app && item.AttachmentId == attachmentText && item.ReservationPrincipalId == principalText &&
            item.ReservationDeviceId == deviceText, cancellationToken).ConfigureAwait(false);
        if (candidate is null)
            throw new MessagingDomainException("not_found", "Attachment reservation not found.", 404);
        var conversationText = candidate.ConversationId;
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
        var now = clock.GetUtcNow();
        var attachmentLocked = await db.MessagingAttachments.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.AttachmentId == attachmentText && item.ConversationId == conversationText && item.ReservationPrincipalId == principalText &&
            item.ReservationDeviceId == deviceText && item.ExpiresAtUtc > now.UtcDateTime &&
            (item.State == nameof(AttachmentState.Reserved) || item.State == nameof(AttachmentState.Committed)))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, item => item.State), cancellationToken).ConfigureAwait(false);
        if (conversationLocked != 1 || deviceLocked != 1 || memberLocked != 1 || attachmentLocked != 1)
            throw new MessagingDomainException("unauthorized", "Attachment completion denied.", 403);
        var row = await db.MessagingAttachments.SingleAsync(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.AttachmentId == attachmentText, cancellationToken).ConfigureAwait(false);
        if (row.ExpiresAtUtc <= clock.GetUtcNow().UtcDateTime)
            throw new MessagingDomainException("unauthorized", "Attachment completion denied.", 403);
        if (row.EncryptedSizeBytes != ciphertext.Length || row.EncryptedDigestSha256 is not { Length: 64 } ||
            !row.EncryptedDigestSha256.All(char.IsAsciiHexDigit) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(ciphertext.Span), Convert.FromHexString(row.EncryptedDigestSha256)))
            throw new MessagingDomainException("invalid_request", "Attachment content does not match its reservation.", 400);
        if (row.State == nameof(AttachmentState.Committed) &&
            (string.IsNullOrWhiteSpace(row.ObjectVersion) || row.ObjectVersion is "pending" or "null" || row.ObjectVersion.Any(char.IsControl)))
            throw new MessagingDomainException("capability_unavailable", "Attachment storage is unavailable.", 503);

        if (row.State == nameof(AttachmentState.Reserved))
        {
            var reference = await storage.RecoverAsync(tenantText, app, attachmentText, row.ObjectKey, row.EncryptedDigestSha256,
                ciphertext.Length, cancellationToken).ConfigureAwait(false)
                ?? await writer.WriteAsync(tenantText, app, attachmentText, row.ObjectKey, ciphertext,
                    row.EncryptedDigestSha256, cancellationToken).ConfigureAwait(false);
            row.ObjectVersion = reference.VersionId;
            row.State = nameof(AttachmentState.Committed);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new AttachmentRecord(tenant, attachmentId, new ConversationId(Ulid.Parse(conversationText)), row.ObjectKey, row.ObjectVersion,
            row.EncryptedSizeBytes, row.EncryptedDigestSha256, AttachmentState.Committed,
            new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAtUtc, DateTimeKind.Utc)));
    }
}
