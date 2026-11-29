using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;
using OpenConnect.Components.Contracts.Messaging;

namespace OpenConnect.Components.Blazor.Messaging;

/// <summary>
/// User- and profile-scoped messaging provider whose realtime connection lifetime is bound to the
/// signed-in user / active profile — NOT to composer open/close state.
/// Observes <see cref="IMessagingRealtimeConnectionService"/> for truthful transport state and never
/// claims <see cref="MessagingConnectionState.Connected"/> without an actual connected transport.
/// Disposes cleanly on logout or profile switch and fences all callbacks by profile epoch.
/// </summary>
public partial class MessagingProvider : ComponentBase, IAsyncDisposable
{
    private const int MaxSeenEventIds = 4096;

    private readonly List<MessagingConversationSummary> _conversations = [];
    private readonly List<MessagingToastNotification> _toasts = [];
    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenEventOrder = new();
    private long _boundEpoch;
    private string? _boundProfileId;
    private bool _disposed;

    private IMessagingProfileManager? _profileManager;
    private IMessagingRealtimeConnectionService? _realtimeConnection;

    [Inject] private IServiceProvider Services { get; set; } = null!;

    /// <summary>Host content rendered inside the messaging provider boundary.</summary>
    [Parameter] public RenderFragment? ChildContent { get; set; }

    /// <summary>Whether the host currently has an authenticated user session.</summary>
    [Parameter] public bool IsAuthenticated { get; set; } = true;

    /// <summary>Current connection state of the user-scoped realtime stream.</summary>
    public MessagingConnectionState ConnectionState { get; private set; } = MessagingConnectionState.Disconnected;

    /// <summary>Sanitized connection or revocation error message, if any.</summary>
    public string? ConnectionStatusMessage { get; private set; }

    /// <summary>Currently active profile epoch bound by this provider.</summary>
    public long BoundProfileEpoch => _boundEpoch;

    /// <summary>Currently active profile ID bound by this provider.</summary>
    public string? BoundProfileId => _boundProfileId;

    /// <summary>Total unread messages across conversations for the active profile.</summary>
    public int TotalUnreadCount => _conversations.Sum(c => Math.Max(0, c.UnreadCount));

    /// <summary>Current inbox conversations for the active profile.</summary>
    public IReadOnlyList<MessagingConversationSummary> Conversations => _conversations;

    /// <summary>Active non-intrusive incoming message toasts.</summary>
    public IReadOnlyList<MessagingToastNotification> Toasts => _toasts;

    /// <summary>Current pending incoming call invitation, if any.</summary>
    public MessagingCallInvitation? PendingIncomingCall { get; private set; }

    /// <summary>Current active voice/media call, if any.</summary>
    public MessagingActiveCall? ActiveCall { get; private set; }

    /// <summary>Raised whenever provider state changes so child components can refresh.</summary>
    public event Action? StateChanged;

    protected override void OnInitialized()
    {
        _profileManager = Services.GetService<IMessagingProfileManager>();
        _realtimeConnection = Services.GetService<IMessagingRealtimeConnectionService>();

        if (_realtimeConnection is not null)
        {
            _realtimeConnection.StateChanged += OnRealtimeStateChanged;
            _realtimeConnection.EventReceived += OnRealtimeEventReceived;
        }

        if (_profileManager is not null)
        {
            _profileManager.ActiveProfileChanged += OnActiveProfileChanged;
            BindToProfile(_profileManager.ActiveProfile, _profileManager.CurrentEpoch);
        }
        else if (IsAuthenticated)
        {
            // Single-company web host mode: stays Disconnected until an actual transport connects.
            _boundEpoch = 1;
            _boundProfileId = "host-web-session";
            ConnectionState = _realtimeConnection is not null
                && string.Equals(_realtimeConnection.BoundProfileId, _boundProfileId, StringComparison.Ordinal)
                ? MapConnectionState(_realtimeConnection.State)
                : MessagingConnectionState.Disconnected;
        }
    }

    protected override void OnParametersSet()
    {
        if (!IsAuthenticated)
        {
            ClearSessionState(MessagingConnectionState.Disconnected, null);
        }
    }

    /// <summary>Updates connection status only if the callback matches the active profile epoch.</summary>
    public bool TryUpdateConnectionState(long epoch, string profileId, MessagingConnectionState state, string? message = null)
    {
        if (!IsCurrentBinding(epoch, profileId))
        {
            return false;
        }

        ConnectionState = state;
        ConnectionStatusMessage = message;
        NotifyStateChanged();
        return true;
    }

    /// <summary>Replaces inbox conversations for the active profile if the epoch matches.</summary>
    public bool TrySetConversations(long epoch, string profileId, IEnumerable<MessagingConversationSummary> conversations)
    {
        if (!IsCurrentBinding(epoch, profileId))
        {
            return false;
        }

        _conversations.Clear();
        _conversations.AddRange(conversations);
        NotifyStateChanged();
        return true;
    }

    /// <summary>
    /// Applies a realtime event envelope with profile-epoch fencing and bounded event-ID deduplication.
    /// Returns <see langword="false"/> if dropped due to stale epoch or duplicate event ID.
    /// </summary>
    public bool TryApplyEvent(long epoch, string profileId, MessagingEventEnvelope envelope, MessagingToastNotification? toast = null)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (!IsCurrentBinding(epoch, profileId))
        {
            return false;
        }

        if (!_seenEventIds.Add(envelope.EventId))
        {
            return false;
        }

        _seenEventOrder.Enqueue(envelope.EventId);
        while (_seenEventOrder.Count > MaxSeenEventIds)
        {
            var oldest = _seenEventOrder.Dequeue();
            _seenEventIds.Remove(oldest);
        }

        if (string.Equals(envelope.Type, MessagingEventTypes.DeviceRevoked, StringComparison.Ordinal))
        {
            ConnectionState = MessagingConnectionState.Revoked;
            ConnectionStatusMessage = "This device was revoked. Re-pair from desktop to reconnect.";
            PendingIncomingCall = null;
            ActiveCall = null;
            NotifyStateChanged();
            return true;
        }

        if (toast is not null)
        {
            _toasts.Insert(0, toast);
            if (_toasts.Count > 5)
            {
                _toasts.RemoveAt(_toasts.Count - 1);
            }
        }

        NotifyStateChanged();
        return true;
    }

    /// <summary>Sets or clears a pending incoming call invitation (never auto-answers).</summary>
    public bool TrySetPendingIncomingCall(long epoch, string profileId, MessagingCallInvitation? invitation)
    {
        if (!IsCurrentBinding(epoch, profileId))
        {
            return false;
        }

        PendingIncomingCall = invitation;
        NotifyStateChanged();
        return true;
    }

    /// <summary>Sets or clears the active call and updates the profile manager's active-call switch guard.</summary>
    public bool TrySetActiveCall(long epoch, string profileId, MessagingActiveCall? activeCall, Func<CancellationToken, ValueTask>? endCallCallback = null)
    {
        if (!IsCurrentBinding(epoch, profileId))
        {
            return false;
        }

        ActiveCall = activeCall;
        _profileManager?.SetActiveCallState(activeCall is not null, endCallCallback);
        NotifyStateChanged();
        return true;
    }

    /// <summary>Dismisses an incoming message toast by ID.</summary>
    public void DismissToast(string notificationId)
    {
        var removed = _toasts.RemoveAll(t => string.Equals(t.NotificationId, notificationId, StringComparison.Ordinal));
        if (removed > 0)
        {
            NotifyStateChanged();
        }
    }

    /// <summary>Disposes active session state and disconnects the realtime transport on explicit logout.</summary>
    public async ValueTask LogoutAsync(CancellationToken cancellationToken = default)
    {
        if (_realtimeConnection is not null)
        {
            await _realtimeConnection.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_profileManager is not null)
        {
            await _profileManager.DeactivateCurrentProfileAsync(cancellationToken).ConfigureAwait(false);
        }

        ClearSessionState(MessagingConnectionState.Disconnected, null);
    }

    private bool IsCurrentBinding(long epoch, string profileId)
    {
        if (_disposed || !IsAuthenticated)
        {
            return false;
        }

        if (_profileManager is not null && !_profileManager.IsCurrentEpoch(epoch, profileId))
        {
            return false;
        }

        return _boundEpoch == epoch && string.Equals(_boundProfileId, profileId, StringComparison.Ordinal);
    }

    private void OnRealtimeStateChanged(long epoch, string profileId, MessagingRealtimeConnectionState state, string? message)
    {
        if (_disposed)
        {
            return;
        }

        if (TryUpdateConnectionState(epoch, profileId, MapConnectionState(state), message))
        {
            _ = InvokeAsync(StateHasChanged);
        }
    }

    private void OnRealtimeEventReceived(long epoch, string profileId, MessagingEventEnvelope envelope)
    {
        if (_disposed)
        {
            return;
        }

        if (TryApplyEvent(epoch, profileId, envelope))
        {
            _ = InvokeAsync(StateHasChanged);
        }
    }

    private void OnActiveProfileChanged(MessagingProfileRecord? profile, long epoch)
    {
        if (_disposed)
        {
            return;
        }

        BindToProfile(profile, epoch);
        _ = InvokeAsync(StateHasChanged);
    }

    private void BindToProfile(MessagingProfileRecord? profile, long epoch)
    {
        _boundEpoch = epoch;
        _boundProfileId = profile?.Identity.ProfileId;
        _conversations.Clear();
        _toasts.Clear();
        _seenEventIds.Clear();
        _seenEventOrder.Clear();
        PendingIncomingCall = null;
        ActiveCall = null;

        if (profile is null)
        {
            ConnectionState = MessagingConnectionState.Disconnected;
            ConnectionStatusMessage = null;
        }
        else if (profile.State == MessagingProfileState.Revoked)
        {
            ConnectionState = MessagingConnectionState.Revoked;
            ConnectionStatusMessage = "This device was revoked. Re-pair from desktop to reconnect.";
        }
        else if (_realtimeConnection is not null
            && _realtimeConnection.BoundProfileEpoch == epoch
            && string.Equals(_realtimeConnection.BoundProfileId, profile.Identity.ProfileId, StringComparison.Ordinal))
        {
            ConnectionState = MapConnectionState(_realtimeConnection.State);
            ConnectionStatusMessage = _realtimeConnection.StatusMessage;
        }
        else
        {
            // Honest state: remain Disconnected until IMessagingRealtimeConnectionService actually connects.
            ConnectionState = MessagingConnectionState.Disconnected;
            ConnectionStatusMessage = null;
        }

        NotifyStateChanged();
    }

    private void ClearSessionState(MessagingConnectionState state, string? message)
    {
        _conversations.Clear();
        _toasts.Clear();
        _seenEventIds.Clear();
        _seenEventOrder.Clear();
        PendingIncomingCall = null;
        ActiveCall = null;
        ConnectionState = state;
        ConnectionStatusMessage = message;
        NotifyStateChanged();
    }

    private static MessagingConnectionState MapConnectionState(MessagingRealtimeConnectionState state) => state switch
    {
        MessagingRealtimeConnectionState.Connecting => MessagingConnectionState.Connecting,
        MessagingRealtimeConnectionState.Connected => MessagingConnectionState.Connected,
        MessagingRealtimeConnectionState.Reconnecting => MessagingConnectionState.Reconnecting,
        MessagingRealtimeConnectionState.Revoked => MessagingConnectionState.Revoked,
        MessagingRealtimeConnectionState.Error => MessagingConnectionState.Error,
        _ => MessagingConnectionState.Disconnected
    };

    private void NotifyStateChanged() => StateChanged?.Invoke();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_profileManager is not null)
        {
            _profileManager.ActiveProfileChanged -= OnActiveProfileChanged;
        }

        if (_realtimeConnection is not null)
        {
            _realtimeConnection.StateChanged -= OnRealtimeStateChanged;
            _realtimeConnection.EventReceived -= OnRealtimeEventReceived;
            await _realtimeConnection.DisconnectAsync().ConfigureAwait(false);
        }

        ClearSessionState(MessagingConnectionState.Disconnected, null);
    }
}
