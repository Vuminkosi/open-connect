using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Core.Messaging;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost.Identity;

// Holds pairing/rotation state, device state and the replacement grant in one
// database transaction. A failed provider request rolls back local consumption.
internal sealed class ProductionAtomicEnrollmentCoordinator(DeviceEnrollmentCoordinator inner,
    IDeviceEnrollmentStore store, OpenConnectDbContext db, TimeProvider clock) : IDeviceEnrollmentCoordinator
{
    public ValueTask<DeviceEnrollmentCreationResult> InitiateEnrollmentAsync(TenantId tenantId, string applicationId, PrincipalId initiatingPrincipalId,
        string issuer, string subject, Uri baseGatewayUrl, TimeSpan? expiry = null, CancellationToken cancellationToken = default) =>
        inner.InitiateEnrollmentAsync(tenantId, applicationId, initiatingPrincipalId, issuer, subject, baseGatewayUrl, expiry, cancellationToken);

    public ValueTask<DeviceEnrollmentRecord> ClaimEnrollmentAsync(string plaintextEnrollmentToken, DeviceId deviceId, string devicePublicKeyBase64,
        string deviceDisplayName, DevicePlatform platform, ReadOnlyMemory<byte> challengeProofSignature, CancellationToken cancellationToken = default) =>
        inner.ClaimEnrollmentAsync(plaintextEnrollmentToken, deviceId, devicePublicKeyBase64, deviceDisplayName, platform, challengeProofSignature, cancellationToken);

    public ValueTask<DeviceEnrollmentRecord> ApproveEnrollmentAsync(TenantId tenantId, string applicationId, PrincipalId approvingPrincipalId,
        EnrollmentId enrollmentId, CancellationToken cancellationToken = default) => inner.ApproveEnrollmentAsync(tenantId, applicationId, approvingPrincipalId, enrollmentId, cancellationToken);

    public ValueTask<DeviceEnrollmentRecord> DenyOrCancelEnrollmentAsync(TenantId tenantId, string applicationId, PrincipalId principalId,
        EnrollmentId enrollmentId, bool isDenial, CancellationToken cancellationToken = default) =>
        inner.DenyOrCancelEnrollmentAsync(tenantId, applicationId, principalId, enrollmentId, isDenial, cancellationToken);

    public ValueTask<DeviceRecord> RevokeDeviceAsync(TenantId tenantId, string applicationId, PrincipalId principalId, DeviceId deviceId,
        CancellationToken cancellationToken = default) => inner.RevokeDeviceAsync(tenantId, applicationId, principalId, deviceId, cancellationToken);

    public ValueTask<MobileTokenBundle> CompleteEnrollmentAsync(TenantId tenantId, EnrollmentId enrollmentId, DeviceId deviceId,
        ReadOnlyMemory<byte> completionProofSignature, string audience, CancellationToken cancellationToken = default) =>
        RunAtomicAsync(async () =>
        {
            var result = await inner.CompleteEnrollmentAsync(tenantId, enrollmentId, deviceId, completionProofSignature, audience, cancellationToken).ConfigureAwait(false);
            var enrollment = await store.GetEnrollmentAsync(tenantId, enrollmentId, cancellationToken).ConfigureAwait(false);
            if (enrollment is null || enrollment.State != EnrollmentState.Consumed || enrollment.ExpiresAt <= clock.GetUtcNow() ||
                result.AccessTokenExpiresAt <= clock.GetUtcNow() || result.RefreshTokenExpiresAt <= clock.GetUtcNow())
                throw new MessagingDomainException(ErrorCodes.EnrollmentExpired, "Enrollment authorization expired.", 410);
            return result;
        }, cancellationToken);

    public async ValueTask<MobileTokenBundle> RotateRefreshTokenAsync(string plaintextRefreshToken, DeviceId deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(plaintextRefreshToken))
            return await inner.RotateRefreshTokenAsync(plaintextRefreshToken, deviceId, cancellationToken).ConfigureAwait(false);
        var grant = await store.GetRefreshGrantByTokenHashAsync(DeviceEnrollmentCoordinator.ComputeTokenHashSha256(plaintextRefreshToken), cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunAtomicAsync(async () =>
            {
                if (grant is not null)
                    await LockFamilyAndDeviceAsync(grant, cancellationToken).ConfigureAwait(false);
                var result = await inner.RotateRefreshTokenAsync(plaintextRefreshToken, deviceId, cancellationToken).ConfigureAwait(false);
                if (grant is null || grant.ExpiresAt <= clock.GetUtcNow() || result.AccessTokenExpiresAt <= clock.GetUtcNow() ||
                    result.RefreshTokenExpiresAt <= clock.GetUtcNow())
                    throw new MessagingDomainException(ErrorCodes.EnrollmentExpired, "Refresh authorization expired.", 401);
                return result;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (MessagingDomainException exception) when (exception.ErrorCode == ErrorCodes.TokenReuseDetected && grant is not null)
        {
            // The inner coordinator's revocation rolled back with the failed rotation.
            await store.RevokeRefreshFamilyAsync(grant.TenantId, grant.FamilyId, clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<MobileTokenBundle> RunAtomicAsync(Func<ValueTask<MobileTokenBundle>> operation, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("An independent enrollment transaction is required.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await operation().ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task LockFamilyAndDeviceAsync(RefreshGrantRecord grant, CancellationToken cancellationToken)
    {
        var tenant = grant.TenantId.Value.ToString();
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(tenant + "\0" + grant.FamilyId));
            var key = BinaryPrimitives.ReadInt64BigEndian(digest);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", cancellationToken).ConfigureAwait(false);
        }
        var device = grant.DeviceId.Value.ToString();
        await db.MessagingDevices.Where(item => item.TenantId == tenant && item.DeviceId == device)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.LastSeenAtUtc, item => item.LastSeenAtUtc), cancellationToken).ConfigureAwait(false);
    }
}
