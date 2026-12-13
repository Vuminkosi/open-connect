using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal interface IProductionDeviceStateReader
{
    ValueTask<bool> IsActiveAsync(ScopedIdentityGrant grant, CancellationToken cancellationToken);
}

internal sealed class ProductionDeviceStateReader(IDeviceEnrollmentStore store) : IProductionDeviceStateReader
{
    public async ValueTask<bool> IsActiveAsync(ScopedIdentityGrant grant, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (grant.DeviceId is not { Length: 26 } value)
            return false;
        Ulid parsed;
        try
        { parsed = Ulid.Parse(value); }
        catch (FormatException) { return false; }
        if (parsed == default || parsed.ToString() != value)
            return false;
        var device = await store.GetDeviceAsync(grant.HostTenantId, new DeviceId(parsed), cancellationToken).ConfigureAwait(false);
        return device is not null && device.TenantId == grant.HostTenantId && device.ApplicationId == grant.ApplicationId &&
            device.PrincipalId == grant.PrincipalId && device.DeviceId.Value == parsed &&
            device.Status == DeviceStatus.Verified && device.RevokedAt is null;
    }
}
