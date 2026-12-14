using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Storage.Minio;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionAttachmentStore(OpenConnectDbContext db, IHttpContextAccessor accessor,
    MinioEncryptedAttachmentStore storage, ConditionalAttachmentWriter writer, TimeProvider clock) : IMessagingAttachmentStore
{
    public async ValueTask<AttachmentRecord> InitUploadAsync(TenantId tenantId, ConversationId conversationId, long encryptedSizeBytes,
        string encryptedDigestSha256, TimeSpan expiry, CancellationToken cancellationToken = default) =>
        await new ProductionAttachmentInitializer(db, accessor, clock).InitializeAsync(tenantId, conversationId, encryptedSizeBytes,
            encryptedDigestSha256, expiry, cancellationToken).ConfigureAwait(false);

    public async ValueTask<AttachmentRecord> CompleteUploadAsync(TenantId tenantId, AttachmentId attachmentId,
        ReadOnlyMemory<byte> encryptedBytes, CancellationToken cancellationToken = default) =>
        await new ProductionAttachmentCommitter(db, accessor, storage, writer, clock)
            .CommitAsync(tenantId, attachmentId, encryptedBytes, cancellationToken).ConfigureAwait(false);

    public async ValueTask<MessagingAttachmentDownload?> DownloadAsync(TenantId tenantId, AttachmentId attachmentId,
        CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || attachmentId.Value == default)
            return null;
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var attachmentText = attachmentId.Value.ToString();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var candidate = await db.MessagingAttachments.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == tenantText &&
            item.ApplicationId == app && item.AttachmentId == attachmentText && item.State == nameof(AttachmentState.Committed), cancellationToken).ConfigureAwait(false);
        if (candidate is null)
            return null;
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
        var attachmentLocked = await db.MessagingAttachments.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.AttachmentId == attachmentText && item.ConversationId == conversationText && item.State == nameof(AttachmentState.Committed))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, item => item.State), cancellationToken).ConfigureAwait(false);
        if (conversationLocked != 1 || deviceLocked != 1 || memberLocked != 1 || attachmentLocked != 1)
            return null;
        var row = await db.MessagingAttachments.AsNoTracking().SingleAsync(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.AttachmentId == attachmentText, cancellationToken).ConfigureAwait(false);
        if (row.EncryptedSizeBytes is <= 0 or > 25 * 1024 * 1024)
            return null;
        var bytes = await storage.ReadAsync(tenantText, app, attachmentText, row.ObjectKey, row.ObjectVersion,
            row.EncryptedDigestSha256, checked((int)row.EncryptedSizeBytes), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var metadata = new AttachmentRecord(tenant, attachmentId, new ConversationId(Ulid.Parse(conversationText)), row.ObjectKey, row.ObjectVersion,
            row.EncryptedSizeBytes, row.EncryptedDigestSha256, AttachmentState.Committed,
            new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAtUtc, DateTimeKind.Utc)));
        return new MessagingAttachmentDownload(metadata, bytes);
    }
}
