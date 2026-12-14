using System.Security.Cryptography;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;
using OpenConnect.Samples.Mobile.Services.SecureStorage;

namespace OpenConnect.Samples.Mobile.Services.QrScanner;

/// <summary>Validated pairing destination metadata returned before claiming enrollment.</summary>
public sealed record ValidatedPairingDestination(
    DeviceEnrollmentQrPayload Payload,
    Uri NormalizedGatewayUri,
    MessagingCompatibilityInfo Compatibility);

/// <summary>Claimed enrollment state awaiting explicit desktop principal approval.</summary>
public sealed record ClaimedEnrollmentSession(
    DeviceEnrollmentQrPayload Payload,
    Uri NormalizedGatewayUri,
    MessagingCompatibilityInfo Compatibility,
    DeviceEnrollmentRecord ClaimedRecord,
    MobileDeviceIdentity DeviceIdentity);

/// <summary>Coordinates the full MOB1 QR device enrollment lifecycle cleanly and fail-closed.</summary>
public interface IMobileEnrollmentService
{
    ValueTask<ValidatedPairingDestination> ValidateAndDiscoverAsync(
        string rawQrPayload,
        CancellationToken cancellationToken = default);

    ValueTask<ClaimedEnrollmentSession> RedeemAsync(
        ValidatedPairingDestination destination,
        CancellationToken cancellationToken = default);

    ValueTask<MessagingProfileRecord> AwaitApprovalAndCompleteAsync(
        ClaimedEnrollmentSession claimedSession,
        Action<string>? onStatusUpdate = null,
        CancellationToken cancellationToken = default);
}

public sealed class MobileEnrollmentService : IMobileEnrollmentService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly IMobileQrScannerService _qrScanner;
    private readonly IOpenConnectMessagingClient _messagingClient;
    private readonly IMessagingProfileManager _profileManager;
    private readonly IMobileDeviceIdentityService _deviceIdentity;

    public MobileEnrollmentService(
        IMobileQrScannerService qrScanner,
        IOpenConnectMessagingClient messagingClient,
        IMessagingProfileManager profileManager,
        IMobileDeviceIdentityService deviceIdentity)
    {
        _qrScanner = qrScanner ?? throw new ArgumentNullException(nameof(qrScanner));
        _messagingClient = messagingClient ?? throw new ArgumentNullException(nameof(messagingClient));
        _profileManager = profileManager ?? throw new ArgumentNullException(nameof(profileManager));
        _deviceIdentity = deviceIdentity ?? throw new ArgumentNullException(nameof(deviceIdentity));
    }

    public async ValueTask<ValidatedPairingDestination> ValidateAndDiscoverAsync(
        string rawQrPayload,
        CancellationToken cancellationToken = default)
    {
        var payload = _qrScanner.ValidateScannedPayload(rawQrPayload);
        var normalizedUri = MessagingProfileIdentity.NormalizeGatewayUri(new Uri(payload.BaseGatewayUrl), allowLoopbackHttp: false);
        var compatibility = await _messagingClient.GetCompatibilityAsync(normalizedUri, allowLoopbackHttp: false, cancellationToken).ConfigureAwait(false);
        return new ValidatedPairingDestination(payload, normalizedUri, compatibility);
    }

    public async ValueTask<ClaimedEnrollmentSession> RedeemAsync(
        ValidatedPairingDestination destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (DateTimeOffset.UtcNow >= destination.Payload.ExpiresAt)
        {
            throw new MessagingDomainException(ErrorCodes.EnrollmentExpired, "This pairing QR code has expired. Generate a new QR code on desktop.", 410);
        }

        Ulid pairingUlid;
        try
        {
            pairingUlid = Ulid.Parse(destination.Payload.PairingId);
        }
        catch
        {
            throw new MessagingDomainException(ErrorCodes.InvalidRequest, "QR payload contains an invalid pairing identifier.", 400);
        }

        var identity = await _deviceIdentity.GetOrCreateIdentityAsync(cancellationToken).ConfigureAwait(false);
        var enrollmentId = new EnrollmentId(pairingUlid);
        var claimChallenge = _deviceIdentity.BuildClaimChallengeBytes(enrollmentId, destination.Payload.EnrollmentToken, identity.DeviceId);
        var signature = await _deviceIdentity.SignProofOfPossessionAsync(claimChallenge, cancellationToken).ConfigureAwait(false);

        try
        {
            var redeemRequest = new RedeemEnrollmentRequest(
                EnrollmentToken: destination.Payload.EnrollmentToken,
                DeviceId: identity.DeviceId,
                DevicePublicKeyBase64: identity.PublicKeySpkiBase64,
                DeviceDisplayName: identity.DeviceDisplayName,
                Platform: identity.Platform,
                ChallengeProofSignatureBase64: Convert.ToBase64String(signature));

            var claimed = await _messagingClient.RedeemEnrollmentAsync(
                destination.NormalizedGatewayUri,
                redeemRequest,
                allowLoopbackHttp: false,
                cancellationToken).ConfigureAwait(false);

            return new ClaimedEnrollmentSession(
                destination.Payload,
                destination.NormalizedGatewayUri,
                destination.Compatibility,
                claimed,
                identity);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(claimChallenge);
            CryptographicOperations.ZeroMemory(signature);
        }
    }

    public async ValueTask<MessagingProfileRecord> AwaitApprovalAndCompleteAsync(
        ClaimedEnrollmentSession claimedSession,
        Action<string>? onStatusUpdate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claimedSession);

        if (string.IsNullOrWhiteSpace(claimedSession.ClaimedRecord.ChallengeNonceBase64))
        {
            throw new MessagingDomainException(ErrorCodes.InvalidRequest, "Gateway did not return a completion challenge nonce.", 502);
        }

        var nonceBytes = Convert.FromBase64String(claimedSession.ClaimedRecord.ChallengeNonceBase64);
        var completionSignature = await _deviceIdentity.SignProofOfPossessionAsync(nonceBytes, cancellationToken).ConfigureAwait(false);

        try
        {
            var completeRequest = new CompleteEnrollmentRequest(
                TenantId: claimedSession.ClaimedRecord.TenantId,
                DeviceId: claimedSession.DeviceIdentity.DeviceId,
                CompletionProofSignatureBase64: Convert.ToBase64String(completionSignature),
                Audience: claimedSession.NormalizedGatewayUri.AbsoluteUri);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var remaining = claimedSession.ClaimedRecord.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new MessagingDomainException(ErrorCodes.EnrollmentExpired, "Pairing expired before desktop approval completed.", 410);
                }

                onStatusUpdate?.Invoke($"Waiting for desktop approval ({Math.Ceiling(remaining.TotalSeconds)}s remaining)…");

                try
                {
                    var tokenBundle = await _messagingClient.CompleteEnrollmentAsync(
                        claimedSession.NormalizedGatewayUri,
                        claimedSession.ClaimedRecord.EnrollmentId,
                        completeRequest,
                        allowLoopbackHttp: false,
                        cancellationToken).ConfigureAwait(false);

                    var profileIdentity = MessagingProfileIdentity.Create(
                        claimedSession.NormalizedGatewayUri,
                        claimedSession.ClaimedRecord.TenantId,
                        claimedSession.ClaimedRecord.ApplicationId,
                        claimedSession.ClaimedRecord.Issuer,
                        claimedSession.ClaimedRecord.Subject,
                        claimedSession.DeviceIdentity.DeviceId,
                        allowLoopbackHttp: false);

                    var profileRecord = new MessagingProfileRecord(
                        Identity: profileIdentity,
                        CompanyDisplayName: claimedSession.Compatibility.CompanyDisplayName,
                        ApplicationDisplayName: claimedSession.Compatibility.ApplicationDisplayName,
                        State: MessagingProfileState.Active,
                        LastSyncedAtUtc: DateTimeOffset.UtcNow);

                    var credentials = new MessagingProfileCredentials(
                        AccessToken: tokenBundle.AccessToken,
                        AccessTokenExpiresAt: tokenBundle.AccessTokenExpiresAt,
                        RefreshToken: tokenBundle.RefreshToken,
                        RefreshTokenExpiresAt: tokenBundle.RefreshTokenExpiresAt,
                        RefreshGrantId: tokenBundle.RefreshGrantId,
                        FamilyId: tokenBundle.FamilyId,
                        DeviceId: tokenBundle.DeviceId);

                    return await _profileManager.AddOrUpdateProfileAsync(
                        profileRecord,
                        credentials,
                        activate: true,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (MessagingDomainException ex) when (
                    string.Equals(ex.ErrorCode, ErrorCodes.EnrollmentInvalidState, StringComparison.Ordinal)
                    && DateTimeOffset.UtcNow < claimedSession.ClaimedRecord.ExpiresAt)
                {
                    // Enrollment is still Claimed (awaiting desktop approval); wait bounded interval and retry.
                    var delay = remaining < PollInterval ? remaining : PollInterval;
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonceBytes);
            CryptographicOperations.ZeroMemory(completionSignature);
        }
    }
}
