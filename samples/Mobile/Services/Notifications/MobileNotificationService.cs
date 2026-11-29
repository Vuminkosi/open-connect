using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;

namespace OpenConnect.Samples.Mobile.Services.Notifications;

/// <summary>
/// Platform notification lifecycle, FCM/push token registration, and opaque wakeup routing adapter.
/// Truthfully reports unconfigured state when no native FCM/APNs token has been provisioned,
/// and registers/revokes tokens against the active profile gateway when supplied.
/// </summary>
public interface IMobileNotificationService
{
    bool IsPushConfigured { get; }
    string PushStatusReason { get; }
    string? RegisteredTokenHandle { get; }
    string? PendingWakeupRoute { get; }

    event Action<string>? WakeupRouteRequested;

    ValueTask<bool> RequestNotificationPermissionAsync(CancellationToken cancellationToken = default);
    ValueTask<PushRegistrationRecord?> RegisterPushTokenAsync(
        PushProviderKind provider,
        string protectedTokenHandle,
        bool consentGranted,
        CancellationToken cancellationToken = default);
    ValueTask RevokeActivePushRegistrationAsync(CancellationToken cancellationToken = default);
    void HandleIncomingWakeupIntent(string? conversationId);
    string? ConsumePendingWakeupRoute();
}

public sealed class MobileNotificationService : IMobileNotificationService
{
    private readonly IMessagingProfileManager _profileManager;
    private readonly IOpenConnectMessagingClient _messagingClient;
    private string? _registeredTokenHandle;
    private string? _pendingWakeupRoute;
    private string? _lastRegistrationError;

    public MobileNotificationService(
        IMessagingProfileManager profileManager,
        IOpenConnectMessagingClient messagingClient)
    {
        _profileManager = profileManager ?? throw new ArgumentNullException(nameof(profileManager));
        _messagingClient = messagingClient ?? throw new ArgumentNullException(nameof(messagingClient));
    }

    public bool IsPushConfigured => !string.IsNullOrWhiteSpace(_registeredTokenHandle);

    public string? RegisteredTokenHandle => Volatile.Read(ref _registeredTokenHandle);

    public string? PendingWakeupRoute => Volatile.Read(ref _pendingWakeupRoute);

    public string PushStatusReason
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_registeredTokenHandle))
            {
                return "Push wake-up notifications are registered with your active company gateway (opaque wake-up only; no message plaintext).";
            }

            if (!string.IsNullOrWhiteSpace(_lastRegistrationError))
            {
                return $"Push registration unavailable: {_lastRegistrationError}. Direct realtime messaging remains active while connected.";
            }

            return "No native FCM token registered (google-services.json not bundled in this no-secret build). Direct realtime WSS delivery remains active while connected.";
        }
    }

    public event Action<string>? WakeupRouteRequested;

    public async ValueTask<bool> RequestNotificationPermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
#if ANDROID
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var status = await Permissions.CheckStatusAsync<Permissions.PostNotifications>().ConfigureAwait(false);
            if (status != PermissionStatus.Granted)
            {
                status = await Permissions.RequestAsync<Permissions.PostNotifications>().ConfigureAwait(false);
            }

            return status == PermissionStatus.Granted;
        }
#endif
        return true;
    }

    public async ValueTask<PushRegistrationRecord?> RegisterPushTokenAsync(
        PushProviderKind provider,
        string protectedTokenHandle,
        bool consentGranted,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(protectedTokenHandle))
        {
            throw new ArgumentException("A non-empty push token handle is required.", nameof(protectedTokenHandle));
        }

        var profile = _profileManager.ActiveProfile;
        if (profile is null || profile.State != MessagingProfileState.Active)
        {
            _lastRegistrationError = "No active company profile";
            return null;
        }

        var epoch = _profileManager.CurrentEpoch;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _profileManager.ActiveProfileCancellationToken);

        try
        {
            var accessToken = await _profileManager.GetValidAccessTokenAsync(
                profile.Identity.ProfileId,
                (identity, refreshToken, ct) => _messagingClient.RefreshTokenAsync(identity, refreshToken, ct),
                cancellationToken: linked.Token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                _lastRegistrationError = "Missing valid access token";
                return null;
            }

            var record = await _messagingClient.RegisterPushAsync(
                profile.Identity,
                accessToken,
                profile.Identity.DeviceId,
                new RegisterPushRequest(provider, protectedTokenHandle.Trim(), consentGranted),
                linked.Token).ConfigureAwait(false);

            if (!_profileManager.IsCurrentEpoch(epoch, profile.Identity.ProfileId))
            {
                return null;
            }

            Volatile.Write(ref _registeredTokenHandle, protectedTokenHandle.Trim());
            Volatile.Write(ref _lastRegistrationError, null);
            return record;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Volatile.Write(ref _lastRegistrationError, ex.Message);
            throw;
        }
    }

    public async ValueTask RevokeActivePushRegistrationAsync(CancellationToken cancellationToken = default)
    {
        var profile = _profileManager.ActiveProfile;
        if (profile is null)
        {
            Volatile.Write(ref _registeredTokenHandle, null);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _profileManager.ActiveProfileCancellationToken);
        var accessToken = await _profileManager.GetValidAccessTokenAsync(
            profile.Identity.ProfileId,
            (identity, refreshToken, ct) => _messagingClient.RefreshTokenAsync(identity, refreshToken, ct),
            cancellationToken: linked.Token).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            await _messagingClient.RevokePushAsync(
                profile.Identity,
                accessToken,
                profile.Identity.DeviceId,
                linked.Token).ConfigureAwait(false);
        }

        Volatile.Write(ref _registeredTokenHandle, null);
    }

    public void HandleIncomingWakeupIntent(string? conversationId)
    {
        var targetRoute = !string.IsNullOrWhiteSpace(conversationId)
            ? $"/thread/{Uri.EscapeDataString(conversationId.Trim())}"
            : "/inbox";

        Volatile.Write(ref _pendingWakeupRoute, targetRoute);
        WakeupRouteRequested?.Invoke(targetRoute);
    }

    public string? ConsumePendingWakeupRoute() => Interlocked.Exchange(ref _pendingWakeupRoute, null);
}
