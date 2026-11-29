namespace OpenConnect.Abstractions.Messaging;

/// <summary>Persists device, refresh-grant, and push-registration revocation as one operation.</summary>
public interface IAtomicDeviceRevocationStore
{
    /// <summary>Revokes the already-authorized device and its dependent credentials atomically.</summary>
    ValueTask<DeviceRecord> RevokeDeviceAtomicallyAsync(DeviceRecord device, DateTimeOffset revokedAt, CancellationToken cancellationToken = default);
}
