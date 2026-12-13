using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionMessagingKeyPackageStore(OpenConnectDbContext db, IHttpContextAccessor accessor, TimeProvider clock) : IMessagingKeyPackageStore
{
    public async ValueTask<DeviceKeyPackage> PublishAsync(DeviceKeyPackage package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var (tenant, app, principal, device) = Scope(accessor);
        var now = clock.GetUtcNow();
        if (package.TenantId != tenant || package.OwnerPrincipalId != principal || package.OwnerAgentId is not null ||
            package.DeviceId != device || package.KeyPackageId.Value == default || package.Consumed || package.ExpiresAt <= now ||
            string.IsNullOrWhiteSpace(package.Protocol) || string.IsNullOrWhiteSpace(package.PublicPackageBase64))
            throw new MessagingDomainException("unauthorized", "Key package publication denied.", 403);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockDeviceAsync(tenant, app, principal, device, cancellationToken).ConfigureAwait(false) || package.ExpiresAt <= clock.GetUtcNow())
            throw new MessagingDomainException("unauthorized", "Key package publication denied.", 403);
        var saved = await new EfDeviceEnrollmentStore<OpenConnectDbContext>(db).PublishKeyPackageAsync(package, app, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public async ValueTask<DeviceKeyPackage?> ConsumeOneAsync(TenantId tenantId, PrincipalId? ownerPrincipalId, AgentId? ownerAgentId,
        DeviceId? deviceId, CancellationToken cancellationToken = default)
    {
        var (tenant, app, _, _) = Scope(accessor);
        if (tenantId != tenant || ownerPrincipalId is not { } owner || owner == default || ownerAgentId is not null)
            return null;
        var tenantText = tenant.Value.ToString();
        var ownerText = owner.Value.ToString();
        var deviceText = deviceId?.Value.ToString();
        var now = clock.GetUtcNow().UtcDateTime;
        var candidates = await db.MessagingKeyPackages.AsNoTracking().Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.OwnerPrincipalId == ownerText && item.OwnerAgentId == null && (deviceText == null || item.DeviceId == deviceText) &&
            !item.Consumed && item.ExpiresAtUtc > now).OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.KeyPackageId)
            .Take(8).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var item in candidates)
        {
            var target = new DeviceId(Ulid.Parse(item.DeviceId));
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await LockDeviceAsync(tenant, app, owner, target, cancellationToken).ConfigureAwait(false))
                continue;
            now = clock.GetUtcNow().UtcDateTime;
            var changed = await db.MessagingKeyPackages.Where(row => row.TenantId == tenantText && row.ApplicationId == app &&
                row.KeyPackageId == item.KeyPackageId && row.OwnerPrincipalId == ownerText && row.OwnerAgentId == null &&
                row.DeviceId == item.DeviceId && !row.Consumed && row.ExpiresAtUtc > now)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Consumed, true).SetProperty(row => row.ConsumedAtUtc, now), cancellationToken)
                .ConfigureAwait(false);
            if (changed != 1)
                continue;
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new DeviceKeyPackage(tenant, new KeyPackageId(Ulid.Parse(item.KeyPackageId)), owner, null, target,
                item.Protocol, item.PublicPackageBase64, AsUtc(item.CreatedAtUtc), AsUtc(item.ExpiresAtUtc), true, AsUtc(now));
        }
        return null;
    }

    private async Task<bool> LockDeviceAsync(TenantId tenant, string app, PrincipalId owner, DeviceId device, CancellationToken cancellationToken)
    {
        var tenantText = tenant.Value.ToString();
        var ownerText = owner.Value.ToString();
        var deviceText = device.Value.ToString();
        return await db.MessagingDevices.Where(item => item.TenantId == tenantText && item.ApplicationId == app &&
            item.PrincipalId == ownerText && item.DeviceId == deviceText && item.Status == nameof(DeviceStatus.Verified) && item.RevokedAtUtc == null)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, item => item.Status), cancellationToken).ConfigureAwait(false) == 1;
    }

    internal static (TenantId Tenant, string Application, PrincipalId Principal, DeviceId Device) Scope(IHttpContextAccessor accessor)
    {
        var user = accessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true || user.Identity.AuthenticationType != ProductionAuthenticationHandler.SchemeName)
            throw new MessagingDomainException("unauthorized", "Key package authorization unavailable.", 403);
        string Claim(string type)
        {
            var claims = user.FindAll(type).ToArray();
            if (claims.Length != 1 || string.IsNullOrWhiteSpace(claims[0].Value))
                throw new MessagingDomainException("unauthorized", "Key package authorization unavailable.", 403);
            return claims[0].Value;
        }
        try
        {
            var tenant = new TenantId(Ulid.Parse(Claim("tenant_id")));
            var app = Claim("application_id");
            var principal = new PrincipalId(Ulid.Parse(Claim(ClaimTypes.NameIdentifier)));
            var device = new DeviceId(Ulid.Parse(Claim("device_id")));
            var cloud = Guid.ParseExact(Claim("cloud_tenant_id"), "D");
            if (tenant == default || principal == default || device.Value == default || !Guid.TryParseExact(app, "D", out var appId) || appId == Guid.Empty)
                throw new MessagingDomainException("unauthorized", "Key package authorization unavailable.", 403);
            if (cloud == Guid.Empty || CloudTenantIdentity.ToHostTenantId(cloud) != tenant || Claim("scope") != "messaging.device")
                throw new MessagingDomainException("unauthorized", "Key package authorization unavailable.", 403);
            return (tenant, app, principal, device);
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        { throw new MessagingDomainException("unauthorized", "Key package authorization unavailable.", 403); }
    }

    private static DateTimeOffset AsUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
