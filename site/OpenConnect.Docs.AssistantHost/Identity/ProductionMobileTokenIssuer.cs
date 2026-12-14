using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

// The enrollment coordinator verifies proof of possession before invoking this issuer.
// Refresh families have a fixed, bounded lifetime and are never extended by rotation.
internal sealed class ProductionMobileTokenIssuer(CloudDeviceGrantClient cloud, IDeviceEnrollmentStore devices,
    IOptions<MessagingHostingOptions> options, TimeProvider clock) : IMobileTokenIssuer
{
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromHours(1);

    public async ValueTask<MobileTokenBundle> IssueAsync(TenantId tenantId, string applicationId, PrincipalId principalId,
        DeviceId deviceId, string issuer, string subject, string audience, CancellationToken cancellationToken = default)
    {
        ValidateInput(tenantId, applicationId, principalId, deviceId, issuer, subject, audience);
        var expiry = clock.GetUtcNow().Add(RefreshLifetime);
        return await CreateAsync(tenantId, applicationId, principalId, deviceId, NewSecret(), expiry, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<MobileTokenBundle> RotateAsync(RefreshGrantRecord existingGrant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(existingGrant);
        ValidateInput(existingGrant.TenantId, existingGrant.ApplicationId, existingGrant.PrincipalId, existingGrant.DeviceId,
            existingGrant.Issuer, existingGrant.Subject, existingGrant.Audience);
        if (existingGrant.Status != RefreshGrantStatus.Active || string.IsNullOrWhiteSpace(existingGrant.FamilyId) ||
            existingGrant.FamilyId.Length > 128 || existingGrant.ExpiresAt <= clock.GetUtcNow())
            throw new UnauthorizedAccessException("Refresh authorization is unavailable.");
        return await CreateAsync(existingGrant.TenantId, existingGrant.ApplicationId, existingGrant.PrincipalId,
            existingGrant.DeviceId, existingGrant.FamilyId, existingGrant.ExpiresAt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MobileTokenBundle> CreateAsync(TenantId tenant, string application, PrincipalId principal,
        DeviceId deviceId, string familyId, DateTimeOffset refreshExpiry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (refreshExpiry <= clock.GetUtcNow() || !await DeviceActiveAsync(tenant, application, principal, deviceId, cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Device authorization is unavailable.");
        var access = await cloud.IssueAsync(tenant, application, principal, deviceId, cancellationToken).ConfigureAwait(false);
        if (refreshExpiry <= clock.GetUtcNow() || !await DeviceActiveAsync(tenant, application, principal, deviceId, cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Device authorization is unavailable.");
        return new MobileTokenBundle(access.Token, access.Expiry, NewSecret(), refreshExpiry,
            new RefreshGrantId(Ulid.NewUlid()), familyId, deviceId);
    }

    private async ValueTask<bool> DeviceActiveAsync(TenantId tenant, string application, PrincipalId principal,
        DeviceId deviceId, CancellationToken cancellationToken)
    {
        var device = await devices.GetDeviceAsync(tenant, deviceId, cancellationToken).ConfigureAwait(false);
        return device is not null && device.TenantId == tenant && device.ApplicationId == application &&
            device.PrincipalId == principal && device.DeviceId == deviceId && device.Status == DeviceStatus.Verified && device.RevokedAt is null;
    }

    private void ValidateInput(TenantId tenant, string application, PrincipalId principal, DeviceId device,
        string issuer, string subject, string audience)
    {
        if (tenant == default || principal == default || device.Value == default ||
            !Guid.TryParseExact(application, "D", out var app) || app == Guid.Empty ||
            string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject) ||
            string.IsNullOrWhiteSpace(audience) || !string.Equals(audience, options.Value.Audience, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Device authorization is unavailable.");
    }

    private static string NewSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try
        { return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
