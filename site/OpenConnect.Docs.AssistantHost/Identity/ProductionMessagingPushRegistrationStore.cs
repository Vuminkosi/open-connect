using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionMessagingPushRegistrationStore(OpenConnectDbContext db, IHttpContextAccessor accessor,
    IDataProtectionProvider protection, TimeProvider clock) : IMessagingPushRegistrationStore
{
    public async ValueTask<PushRegistrationRecord> RegisterAsync(TenantId tenantId, string applicationId, PrincipalId principalId,
        DeviceId deviceId, PushProviderKind provider, string protectedTokenHandle, bool consentGranted, CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || applicationId != app || principalId != principal || deviceId != device || !Enum.IsDefined(provider) ||
            !consentGranted || string.IsNullOrWhiteSpace(protectedTokenHandle) || Encoding.UTF8.GetByteCount(protectedTokenHandle) > 512 ||
            protectedTokenHandle.Any(char.IsControl))
            throw new MessagingDomainException("unauthorized", "Push registration denied.", 403);
        var protector = protection.CreateProtector("OpenConnect.Messaging.PushRegistration.v1", tenant.Value.ToString(), app,
            principal.Value.ToString(), device.Value.ToString(), provider.ToString());
        var encrypted = protector.Protect(protectedTokenHandle);
        if (encrypted.Length > 1024)
            throw new MessagingDomainException("invalid_request", "Push registration is too large.", 400);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var locked = await db.MessagingDevices.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.PrincipalId == principalText && item.DeviceId == deviceText && item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, item => item.Status), cancellationToken).ConfigureAwait(false);
        if (locked != 1)
            throw new MessagingDomainException("unauthorized", "Push registration denied.", 403);
        var now = clock.GetUtcNow();
        var providerText = provider.ToString();
        await db.MessagingPushRegistrations.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.PrincipalId == principalText && item.DeviceId == deviceText && item.Provider == providerText && item.Status == nameof(PushRegistrationStatus.Active))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(PushRegistrationStatus.Revoked))
                .SetProperty(item => item.ConsentGranted, false).SetProperty(item => item.UpdatedAtUtc, now.UtcDateTime), cancellationToken).ConfigureAwait(false);
        var id = new PushRegistrationId(Ulid.NewUlid());
        db.MessagingPushRegistrations.Add(new MessagingPushRegistrationEntity
        {
            TenantId = tenantText,
            ApplicationId = app,
            RegistrationId = id.Value.ToString(),
            PrincipalId = principalText,
            DeviceId = deviceText,
            Provider = providerText,
            ProtectedTokenHandle = encrypted,
            ConsentGranted = true,
            Status = nameof(PushRegistrationStatus.Active),
            UpdatedAtUtc = now.UtcDateTime
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PushRegistrationRecord(tenant, app, id, principal, device, provider, protectedTokenHandle, true, PushRegistrationStatus.Active, now);
    }

    public async ValueTask<bool> RevokeAsync(TenantId tenantId, PrincipalId principalId, DeviceId deviceId,
        PushProviderKind? provider = null, CancellationToken cancellationToken = default)
    {
        var (tenant, app, principal, device) = ProductionMessagingKeyPackageStore.Scope(accessor);
        if (tenantId != tenant || principalId != principal || deviceId != device || provider.HasValue && !Enum.IsDefined(provider.Value))
            return false;
        var tenantText = tenant.Value.ToString();
        var principalText = principal.Value.ToString();
        var deviceText = device.Value.ToString();
        var providerText = provider?.ToString();
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var locked = await db.MessagingDevices.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.PrincipalId == principalText && item.DeviceId == deviceText)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, item => item.Status), cancellationToken).ConfigureAwait(false);
        if (locked != 1)
            return false;
        var count = await db.MessagingPushRegistrations.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.PrincipalId == principalText && item.DeviceId == deviceText && (providerText == null || item.Provider == providerText) &&
            item.Status == nameof(PushRegistrationStatus.Active))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, nameof(PushRegistrationStatus.Revoked))
                .SetProperty(item => item.ConsentGranted, false).SetProperty(item => item.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return count > 0;
    }
}
